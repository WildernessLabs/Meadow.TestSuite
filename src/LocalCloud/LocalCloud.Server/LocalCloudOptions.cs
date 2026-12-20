namespace LocalCloud.Server;

public class LocalCloudOptions
{
    public const string SectionName = "LocalCloud";

    /// <summary>Hostname of the MQTT broker as seen from this server.</summary>
    public string MqttHost { get; set; } = "localhost";

    public int MqttPort { get; set; } = 1883;

    /// <summary>Broker admin account (Mosquitto dynamic-security). Used to publish and to manage device credentials.</summary>
    public string MqttUsername { get; set; } = "admin";

    public string MqttPassword { get; set; } = "localcloud-admin";

    /// <summary>
    /// Org ID used in topics for devices running with UseAuthentication=false. Without a JWT,
    /// Meadow.Core cannot learn its org, so it subscribes to the *literal* topic
    /// "{OID}/commands/{ID}". Leave empty to use that literal.
    /// </summary>
    public string? OrgId { get; set; }

    /// <summary>Org assigned to devices provisioned without an orgId. Goes into the JWT "oid" claim.</summary>
    public string DefaultOrgId { get; set; } = "local";

    /// <summary>
    /// When true, telemetry and package downloads require a valid device JWT, and the broker
    /// rejects anonymous clients. When false, both authenticated and unauthenticated devices work.
    /// </summary>
    public bool RequireAuth { get; set; }

    /// <summary>Meadow.Core re-authenticates every 60 minutes (TokenExpirationPeriod); Meadow.Cloud issues 60-minute tokens.</summary>
    public int TokenLifetimeMinutes { get; set; } = 60;

    public string TokenIssuer { get; set; } = "localcloud";

    public string TokenAudience { get; set; } = "meadow-device";

    /// <summary>
    /// Base URL the device uses to download OTA packages (e.g. http://192.168.1.50:5080).
    /// When empty, the scheme/host of the admin request is used.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    public string DataDirectory { get; set; } = "data";

    /// <summary>Meadow CLI firmware cache (one folder per OS version), used for OS bundles.</summary>
    public string FirmwareDirectory { get; set; } = "firmware";

    /// <summary>Maximum records of each kind (logs, events) kept in memory.</summary>
    public int MaxRecords { get; set; } = 10_000;

    public string UnauthenticatedOrgId => string.IsNullOrWhiteSpace(OrgId) ? "{OID}" : OrgId;
}
