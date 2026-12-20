using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalCloud.Server;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<LocalCloudOptions>(builder.Configuration.GetSection(LocalCloudOptions.SectionName));
builder.Services.AddSingleton<RecordStore>();
builder.Services.AddSingleton<FirmwareStore>();
builder.Services.AddSingleton<PackageStore>();
builder.Services.AddSingleton<DeviceStore>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<MqttPublisher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttPublisher>());
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.WriteIndented = true;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});
// Large .mpak uploads
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 512L * 1024 * 1024);

var app = builder.Build();
var log = app.Logger;
var options = app.Services.GetRequiredService<IOptions<LocalCloudOptions>>().Value;

// Create the signing key at startup rather than on the first login.
app.Services.GetRequiredService<TokenService>();

app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex) when (ex is PackageUploadException or DeviceProvisioningException)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});

// ---------------------------------------------------------------------------
// Device-facing endpoints (what Meadow.Core calls)
// ---------------------------------------------------------------------------

// Meadow.Cloud dual-routes everything under /api and /api/v1, so we do too.
string[] prefixes = { "/api", "/api/v1" };
foreach (var prefix in prefixes)
{
    // Core: CloudDataQueue posts single items to /api/logs and /api/events and,
    // when draining a backlog, arrays to /api/bulklogs and /api/bulkevents.
    app.MapPost($"{prefix}/logs", (HttpRequest req, RecordStore store, TokenService tokens) => Collect(req, store, tokens, "logs", bulk: false));
    app.MapPost($"{prefix}/events", (HttpRequest req, RecordStore store, TokenService tokens) => Collect(req, store, tokens, "events", bulk: false));
    app.MapPost($"{prefix}/bulklogs", (HttpRequest req, RecordStore store, TokenService tokens) => Collect(req, store, tokens, "logs", bulk: true));
    app.MapPost($"{prefix}/bulkevents", (HttpRequest req, RecordStore store, TokenService tokens) => Collect(req, store, tokens, "events", bulk: true));

    // Device login -- Meadow.Cloud's DeviceController.DeviceLogin. Anonymous: possession of the
    // private key is what proves identity, because only it can decrypt the response.
    app.MapPost($"{prefix}/devices/login", async (
        DeviceLoginRequest body, DeviceStore devices, TokenService tokens, MqttPublisher mqtt, CancellationToken ct) =>
    {
        var device = string.IsNullOrWhiteSpace(body?.Id) ? null : devices.Get(body.Id);
        if (device == null)
        {
            // Core logs: "this device has likely not been provisioned"
            log.LogWarning("Login from unprovisioned device {Id}", body?.Id);
            return Results.NotFound();
        }

        var jwt = tokens.CreateJwt(device);
        try
        {
            await mqtt.SetDeviceCredentialsAsync(device.Id, device.OrgId, jwt, ct);
        }
        catch (Exception ex)
        {
            log.LogError("Could not set broker credentials for {Id}: {Message}", device.Id, ex.Message);
        }
        devices.MarkLogin(device);
        log.LogInformation("Device {Id} logged in (org {Org})", device.Id, device.OrgId);

        return Results.Ok(tokens.CreateLoginResponse(device, jwt));
    });

    // OTA download -- same route as Meadow.Cloud. Core resumes partial downloads with
    // a Range header and verifies the finished file against "Content-Digest: meadowCrc=<hex>".
    app.MapGet($"{prefix}/packages/{{id}}/download", (string id, bool? withOs, HttpContext ctx, PackageStore packages, TokenService tokens) =>
    {
        var (_, denied) = Authorize(ctx.Request, tokens);
        if (denied != null) return denied;

        var package = packages.Get(id);
        if (package == null) return Results.NotFound();

        var useBundle = withOs == true;
        if (useBundle && !package.HasOsBundle)
        {
            return Results.NotFound(new { error = $"Package {id} has no OS bundle" });
        }

        ctx.Response.Headers["Content-Digest"] = $"meadowCrc={(useBundle ? package.OsBundleCrc : package.Crc)}";
        var fileName = useBundle ? Path.GetFileNameWithoutExtension(package.Name) + PackageStore.WithOsSuffix + ".mpak" : package.Name;
        return Results.File(packages.MpakPath(package.Id, useBundle), "application/octet-stream", fileName, enableRangeProcessing: true);
    });

    // -----------------------------------------------------------------------
    // Device provisioning (Meadow.Cloud-compatible shapes; no user auth)
    // -----------------------------------------------------------------------

    // Register a device: { "id": "...", "publicKey": "-----BEGIN PUBLIC KEY-----...", "orgId"?, "name"?, "collectionId"? }
    // Same body `meadow device provision` sends. Re-registering updates name/key.
    app.MapPost($"{prefix}/devices", (AddDeviceRequest body, DeviceStore devices) =>
    {
        var device = devices.Add(body);
        log.LogInformation("Provisioned device {Id} in org {Org}", device.Id, device.OrgId);
        return Results.Ok(device);
    });

    app.MapGet($"{prefix}/devices", (DeviceStore devices) => Results.Ok(devices.List()));

    app.MapGet($"{prefix}/devices/{{id}}", (string id, DeviceStore devices) =>
        devices.Get(id) is { } d ? Results.Ok(d) : Results.NotFound());

    app.MapPost($"{prefix}/devices/{{id}}", (string id, UpdateDeviceRequest body, DeviceStore devices) =>
        devices.Update(id, body) is { } d ? Results.Ok(d) : Results.NotFound());

    // Meadow.Cloud: deleting a device that does not exist still succeeds.
    app.MapDelete($"{prefix}/devices/{{id}}", async (string id, DeviceStore devices, MqttPublisher mqtt, CancellationToken ct) =>
    {
        var normalized = DeviceStore.NormalizeId(id);
        devices.Delete(normalized);
        await mqtt.RemoveDeviceCredentialsAsync(normalized, ct);
        return Results.Ok();
    });

    // -----------------------------------------------------------------------
    // Package management (Meadow.Cloud-compatible shapes, no auth)
    // -----------------------------------------------------------------------

    // Upload: multipart/form-data with "file" (the .mpak) and optional "json"
    // ({ description, osVersion, crc, fileSize } -- what `meadow cloud package upload` sends).
    // Optional ?id= picks the package id (default: random). If the package targets an OS
    // version (osVersion field or info.json) and the firmware cache has that version, an
    // app+OS bundle is built, as Meadow.Cloud does.
    app.MapPost($"{prefix}/packages", async (HttpRequest req, PackageStore packages, string? id, CancellationToken ct) =>
    {
        if (!req.HasFormContentType)
        {
            return Results.BadRequest(new { error = "Use multipart/form-data with a 'file' part (and optional 'json' part)" });
        }

        var form = await req.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file == null) return Results.BadRequest(new { error = "multipart upload must include a 'file' part" });

        var meta = new PackageUploadMetadata();
        if (form.TryGetValue("json", out var json) && !string.IsNullOrWhiteSpace(json))
        {
            meta = JsonSerializer.Deserialize<PackageUploadMetadata>(json.ToString(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? meta;
        }

        await using var stream = file.OpenReadStream();
        var (package, warnings) = await packages.SaveAsync(
            id ?? Path.GetFileNameWithoutExtension(file.FileName), file.FileName, stream, meta, ct);

        return Results.Created($"/api/packages/{package.Id}", new { package, warnings });
    }).DisableAntiforgery();

    app.MapGet($"{prefix}/packages", (PackageStore packages) => Results.Ok(packages.List()));

    app.MapGet($"{prefix}/packages/{{id}}", (string id, PackageStore packages) =>
        packages.Get(id) is { } p ? Results.Ok(p) : Results.NotFound());

    app.MapDelete($"{prefix}/packages/{{id}}", (string id, PackageStore packages) =>
        packages.Delete(id) ? Results.NoContent() : Results.NotFound());

    // Publish: Meadow.Cloud publishes to a collection; LocalCloud takes device IDs.
    // Body: { "deviceIds": ["ABC..."], "metadata": "optional string" }
    app.MapPost($"{prefix}/packages/{{id}}/publish", async (
        string id, PublishRequest body, HttpRequest req, PackageStore packages, DeviceStore devices,
        MqttPublisher mqtt, RecordStore store, CancellationToken ct) =>
    {
        if (body.DeviceIds == null || body.DeviceIds.Length == 0)
        {
            return Results.BadRequest(new { error = "deviceIds is required" });
        }
        return await PublishOta(id, body.DeviceIds, body.Metadata, req, packages, devices, mqtt, store, ct);
    });
}

// Firmware versions available for OS bundles (from the mounted Meadow CLI cache).
app.MapGet("/api/firmware", (FirmwareStore firmware) => Results.Ok(new { directory = firmware.Root, versions = firmware.List() }));

// Public half of the JWT signing key, for verifying device tokens independently.
app.MapGet("/.well-known/jwks.json", (TokenService tokens) => Results.Ok(tokens.Jwks()));

// ---------------------------------------------------------------------------
// Admin / test-harness endpoints
// ---------------------------------------------------------------------------

app.MapGet("/health", (MqttPublisher mqtt, RecordStore store, DeviceStore devices) => Results.Ok(new
{
    status = mqtt.IsConnected && mqtt.BrokerConfigured ? "ok" : "degraded",
    mqttConnected = mqtt.IsConnected,
    brokerConfigured = mqtt.BrokerConfigured,
    mqtt = $"{options.MqttHost}:{options.MqttPort}",
    requireAuth = options.RequireAuth,
    unauthenticatedOrgId = options.UnauthenticatedOrgId,
    defaultOrgId = options.DefaultOrgId,
    provisionedDevices = devices.List().Count,
    records = store.Stats()
}));

app.MapGet("/admin/{kind:regex(^(logs|events|publishes)$)}", (string kind, RecordStore store, long? since, int? limit) =>
    Results.Ok(store.Get(kind, since ?? 0, limit ?? 1000)));

app.MapDelete("/admin/records", (RecordStore store) =>
{
    store.Clear();
    return Results.NoContent();
});

// Send a command. Body: { "commandName": "Reboot", "arguments": { ... } }
// Publishes to <org>/commands/<DEVICEID> with user property commandName; the
// payload is the arguments object (Core deserializes it as the command's fields).
app.MapPost("/admin/devices/{deviceId}/commands", async (
    string deviceId, CommandRequest body, DeviceStore devices, MqttPublisher mqtt, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.CommandName))
    {
        return Results.BadRequest(new { error = "commandName is required" });
    }

    var payloadJson = body.Arguments.HasValue && body.Arguments.Value.ValueKind != JsonValueKind.Null
        ? body.Arguments.Value.GetRawText()
        : "{}";

    var topics = TopicsFor(deviceId, "commands", devices);
    foreach (var topic in topics)
    {
        await mqtt.PublishAsync(topic, Encoding.UTF8.GetBytes(payloadJson),
            new Dictionary<string, string> { ["commandName"] = body.CommandName }, ct);
    }

    return Results.Accepted(value: new { topics, commandName = body.CommandName, payload = JsonDocument.Parse(payloadJson).RootElement });
});

// Single-device publish shortcut. Body: { "packageId": "...", "metadata": "..." }
app.MapPost("/admin/devices/{deviceId}/ota", (
    string deviceId, OtaRequest body, HttpRequest req, PackageStore packages, DeviceStore devices,
    MqttPublisher mqtt, RecordStore store, CancellationToken ct) =>
    PublishOta(body.PackageId, new[] { deviceId }, body.Metadata, req, packages, devices, mqtt, store, ct));

app.Run();

// ---------------------------------------------------------------------------

// Topics a device listens on. An authenticated device substitutes {OID} with the "oid"
// claim (its provisioned org); an unauthenticated one keeps the literal "{OID}". Publish to
// whichever apply so a provisioned device works in either mode.
List<string> TopicsFor(string deviceId, string kind, DeviceStore devices)
{
    var id = DeviceStore.NormalizeId(deviceId);
    var orgs = new List<string>();
    if (devices.Get(id) is { } device) orgs.Add(device.OrgId);
    if (!options.RequireAuth) orgs.Add(options.UnauthenticatedOrgId);
    if (orgs.Count == 0) orgs.Add(options.DefaultOrgId);
    return orgs.Distinct().Select(org => $"{org}/{kind}/{id}").ToList();
}

// Bearer-token check for device endpoints. A presented token must be valid (Core reacts to
// 401 by logging in again, as with Meadow.Cloud). A missing token is accepted unless RequireAuth.
(DeviceClaims? Claims, IResult? Denied) Authorize(HttpRequest req, TokenService tokens)
{
    var header = req.Headers.Authorization.ToString();
    if (string.IsNullOrEmpty(header))
    {
        return options.RequireAuth
            ? (null, Results.Problem(title: "Device token required", statusCode: StatusCodes.Status401Unauthorized))
            : (null, null);
    }

    var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
    var claims = tokens.Validate(token, out var error);
    if (claims == null)
    {
        log.LogWarning("Rejected device token from {Remote}: {Error}", req.HttpContext.Connection.RemoteIpAddress, error);
        return (null, Results.Problem(title: $"Invalid device token: {error}", statusCode: StatusCodes.Status401Unauthorized));
    }
    return (claims, null);
}

async Task<IResult> PublishOta(
    string packageId, string[] deviceIds, string? metadata, HttpRequest req,
    PackageStore packages, DeviceStore devices, MqttPublisher mqtt, RecordStore store, CancellationToken ct)
{
    var package = string.IsNullOrWhiteSpace(packageId) ? null : packages.Get(packageId);
    if (package == null)
    {
        return Results.NotFound(new { error = $"Unknown package '{packageId}'. Upload it with POST /api/packages first." });
    }

    var baseUrl = string.IsNullOrWhiteSpace(options.PublicBaseUrl)
        ? $"{req.Scheme}://{req.Host}"
        : options.PublicBaseUrl.TrimEnd('/');

    var published = packages.MarkPublished(package);

    // Same shape as Meadow.Cloud's OtaMessage (MeadowCloud/Controllers/Messages/OtaMessage.cs),
    // which Core deserializes into Meadow.Update.UpdateMessage.
    var message = new Dictionary<string, object?>
    {
        ["Name"] = package.Name,
        ["Description"] = package.Description,
        ["Metadata"] = metadata ?? "",
        ["Crc"] = package.Crc,
        ["FileSize"] = package.FileSize,
        ["MpakId"] = package.Id,
        ["MpakDownloadUrl"] = $"{baseUrl}/api/packages/{package.Id}/download",
        ["TargetDevices"] = new[] { "*" },
        ["PublishedOn"] = published.LastPublishedAt!.Value.UtcDateTime,
    };
    // Meadow.Cloud only advertises the OS bundle when the package targets an OS version.
    // Core downloads it instead of the app-only mpak when OsVersion != the device's OS.
    if (package.HasOsBundle)
    {
        message["OsVersion"] = package.OsVersion;
        message["MpakWithOsDownloadUrl"] = $"{baseUrl}/api/packages/{package.Id}/download?withos=true";
    }

    var payload = JsonSerializer.SerializeToUtf8Bytes(message);
    var topics = new List<string>();
    foreach (var deviceId in deviceIds.Distinct(StringComparer.OrdinalIgnoreCase))
    {
        foreach (var topic in TopicsFor(deviceId, "ota", devices))
        {
            await mqtt.PublishAsync(topic, payload, cancellationToken: ct);
            topics.Add(topic);
        }
    }

    store.Add("publishes", req.Path, req.HttpContext.Connection.RemoteIpAddress?.ToString(),
        new[] { JsonSerializer.SerializeToElement(new { packageId = package.Id, topics, message }) });

    return Results.Accepted(value: new { topics, message });
}

async Task<IResult> Collect(HttpRequest req, RecordStore store, TokenService tokens, string kind, bool bulk)
{
    var (claims, denied) = Authorize(req, tokens);
    if (denied != null) return denied;

    JsonDocument doc;
    try
    {
        doc = await JsonDocument.ParseAsync(req.Body);
    }
    catch (JsonException ex)
    {
        log.LogWarning("Rejected malformed {Kind} payload from {Remote}: {Message}", kind, req.HttpContext.Connection.RemoteIpAddress, ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }

    using (doc)
    {
        var root = doc.RootElement;
        var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : new List<JsonElement> { root };
        if (bulk && root.ValueKind != JsonValueKind.Array)
        {
            log.LogWarning("Bulk {Kind} endpoint received a non-array payload; storing it as a single record", kind);
        }

        var added = store.Add(kind, req.Path, req.HttpContext.Connection.RemoteIpAddress?.ToString(), items, claims?.DeviceId);
        foreach (var r in added)
        {
            log.LogInformation("[{Kind} #{Seq}] {Device} {Payload}", kind, r.Sequence, r.DeviceId ?? "(anonymous)", r.Payload.GetRawText());
        }
        return Results.Ok();
    }
}

record CommandRequest(string CommandName, JsonElement? Arguments);

record PublishRequest(string[]? DeviceIds, string? Metadata);

record OtaRequest(string PackageId, string? Metadata);
