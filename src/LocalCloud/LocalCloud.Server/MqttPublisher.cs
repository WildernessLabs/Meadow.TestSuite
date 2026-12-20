using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace LocalCloud.Server;

/// <summary>
/// Long-lived MQTT v5 connection to the broker as its admin user. It publishes commands and
/// OTA notifications (v5 is required: Core reads the command name from a user property) and
/// manages device credentials through Mosquitto's dynamic-security plugin, the local
/// equivalent of EMQX validating Meadow.Cloud's device JWTs.
/// </summary>
public class MqttPublisher : BackgroundService
{
    private const string DynsecTopic = "$CONTROL/dynamic-security/v1";
    private const string DynsecResponseTopic = DynsecTopic + "/response";
    private const string ServerRole = "localcloud-all";
    private const string AnonymousGroup = "anonymous";

    private readonly LocalCloudOptions _options;
    private readonly ILogger<MqttPublisher> _logger;
    private readonly IMqttClient _client;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _dynsecLock = new(1, 1);
    private TaskCompletionSource<JsonArray>? _pendingDynsec;

    public MqttPublisher(IOptions<LocalCloudOptions> options, ILogger<MqttPublisher> logger)
    {
        _options = options.Value;
        _logger = logger;
        _client = new MqttFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += e =>
        {
            if (e.ApplicationMessage.Topic == DynsecResponseTopic)
            {
                var json = JsonNode.Parse(Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment));
                _pendingDynsec?.TrySetResult(json?["responses"]?.AsArray() ?? new JsonArray());
            }
            return Task.CompletedTask;
        };
    }

    public bool IsConnected => _client.IsConnected;

    public bool BrokerConfigured { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await EnsureConnectedAsync(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_client.IsConnected) return;

        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (_client.IsConnected) return;

            var options = new MqttClientOptionsBuilder()
                .WithClientId($"localcloud-{Environment.MachineName}")
                .WithTcpServer(_options.MqttHost, _options.MqttPort)
                .WithCredentials(_options.MqttUsername, _options.MqttPassword)
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .WithCleanSession(true)
                .Build();

            await _client.ConnectAsync(options, cancellationToken);
            await _client.SubscribeAsync(DynsecResponseTopic, MqttQualityOfServiceLevel.AtLeastOnce, cancellationToken);
            _logger.LogInformation("Connected to MQTT broker {Host}:{Port} as {User}", _options.MqttHost, _options.MqttPort, _options.MqttUsername);

            await ConfigureBrokerAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("MQTT connect to {Host}:{Port} failed: {Message}", _options.MqttHost, _options.MqttPort, ex.Message);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// Idempotent broker setup: give the admin user full publish/subscribe rights, and decide
    /// what anonymous clients (devices with UseAuthentication=false) may do.
    /// </summary>
    private async Task ConfigureBrokerAsync(CancellationToken ct)
    {
        // Changing a client's roles makes Mosquitto disconnect that client, so only grant the
        // admin its role when it is missing (first start); the reconnect loop then picks up.
        if (!await ClientHasRoleAsync(_options.MqttUsername, ServerRole, ct))
        {
            _logger.LogInformation("Granting {User} publish/subscribe rights (the broker will reconnect this client)", _options.MqttUsername);
            await DynsecAsync(ct,
                Cmd("createRole", new() { ["rolename"] = ServerRole, ["acls"] = AllAcls("#") }),
                Cmd("addClientRole", new() { ["username"] = _options.MqttUsername, ["rolename"] = ServerRole }));
            return;
        }

        var responses = await DynsecAsync(ct,
            Cmd("createGroup", new() { ["groupname"] = AnonymousGroup }),
            Cmd("setAnonymousGroup", new() { ["groupname"] = AnonymousGroup }),
            _options.RequireAuth
                ? Cmd("removeGroupRole", new() { ["groupname"] = AnonymousGroup, ["rolename"] = ServerRole })
                : Cmd("addGroupRole", new() { ["groupname"] = AnonymousGroup, ["rolename"] = ServerRole }));

        BrokerConfigured = responses != null;
        _logger.LogInformation("Broker configured: anonymous clients {Access}",
            _options.RequireAuth ? "denied (RequireAuth=true)" : "allowed");
    }

    /// <summary>
    /// Called on each device login: the device's MQTT username is its ID and its password is
    /// the JWT just issued (Core connects with exactly those credentials). Access is limited to
    /// "{orgId}/#", the same scope as the token's mqtt-acl claim.
    /// </summary>
    public async Task SetDeviceCredentialsAsync(string deviceId, string orgId, string jwt, CancellationToken ct)
    {
        await EnsureConnectedAsync(ct);
        var role = $"org-{orgId}";
        var hasRole = await ClientHasRoleAsync(deviceId, role, ct);
        var commands = new List<JsonObject>
        {
            Cmd("createRole", new() { ["rolename"] = role, ["acls"] = AllAcls($"{orgId}/#") }),
            Cmd("createClient", new() { ["username"] = deviceId, ["password"] = jwt }),
            Cmd("setClientPassword", new() { ["username"] = deviceId, ["password"] = jwt }),
        };
        if (!hasRole)
        {
            commands.Add(Cmd("addClientRole", new() { ["username"] = deviceId, ["rolename"] = role }));
        }
        await DynsecAsync(ct, commands.ToArray());
    }

    private async Task<bool> ClientHasRoleAsync(string username, string role, CancellationToken ct)
    {
        var responses = await DynsecAsync(ct, Cmd("getClient", new() { ["username"] = username }));
        var roles = responses?.FirstOrDefault()?["data"]?["client"]?["roles"]?.AsArray();
        return roles?.Any(r => r?["rolename"]?.GetValue<string>() == role) == true;
    }

    /// <summary>Revokes a device's broker access (on device delete).</summary>
    public async Task RemoveDeviceCredentialsAsync(string deviceId, CancellationToken ct)
    {
        if (!_client.IsConnected) return;
        await DynsecAsync(ct, Cmd("deleteClient", new() { ["username"] = deviceId }));
    }

    public async Task PublishAsync(
        string topic,
        byte[] payload,
        IDictionary<string, string>? userProperties = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureConnectedAsync(cancellationToken);
        if (!_client.IsConnected)
        {
            throw new InvalidOperationException($"Not connected to MQTT broker {_options.MqttHost}:{_options.MqttPort}");
        }

        var builder = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithContentType("application/json")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (userProperties != null)
        {
            foreach (var (name, value) in userProperties)
            {
                builder.WithUserProperty(name, value);
            }
        }

        var result = await _client.PublishAsync(builder.Build(), cancellationToken);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"MQTT publish to '{topic}' failed: {result.ReasonCode} {result.ReasonString}");
        }

        _logger.LogInformation("Published {Bytes} bytes to {Topic}", payload.Length, topic);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_client.IsConnected)
        {
            await _client.DisconnectAsync(cancellationToken: cancellationToken);
        }
        await base.StopAsync(cancellationToken);
    }

    /// <summary>Sends dynamic-security commands and waits for the reply. "Already exists"-style errors are expected and ignored.</summary>
    private async Task<JsonArray?> DynsecAsync(CancellationToken ct, params JsonObject[] commands)
    {
        await _dynsecLock.WaitAsync(ct);
        try
        {
            _pendingDynsec = new TaskCompletionSource<JsonArray>(TaskCreationOptions.RunContinuationsAsynchronously);
            var body = new JsonObject { ["commands"] = new JsonArray(commands.Select(c => (JsonNode)c).ToArray()) };
            await _client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(DynsecTopic)
                .WithPayload(body.ToJsonString())
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct);

            var completed = await Task.WhenAny(_pendingDynsec.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
            if (completed != _pendingDynsec.Task)
            {
                _logger.LogWarning("No reply from the broker's dynamic-security plugin. Is it enabled in mosquitto.conf?");
                return null;
            }

            var responses = await _pendingDynsec.Task;
            foreach (var r in responses)
            {
                var error = r?["error"]?.GetValue<string>();
                if (error != null && !error.Contains("already", StringComparison.OrdinalIgnoreCase)
                                  && !error.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("dynamic-security {Command}: {Error}", r?["command"]?.GetValue<string>(), error);
                }
            }
            return responses;
        }
        finally
        {
            _pendingDynsec = null;
            _dynsecLock.Release();
        }
    }

    private static JsonObject Cmd(string command, JsonObject args)
    {
        args["command"] = command;
        return args;
    }

    private static JsonArray AllAcls(string topic) => new(
        new JsonObject { ["acltype"] = "publishClientSend", ["topic"] = topic, ["allow"] = true },
        new JsonObject { ["acltype"] = "publishClientReceive", ["topic"] = topic, ["allow"] = true },
        new JsonObject { ["acltype"] = "subscribePattern", ["topic"] = topic, ["allow"] = true },
        new JsonObject { ["acltype"] = "unsubscribePattern", ["topic"] = topic, ["allow"] = true });
}
