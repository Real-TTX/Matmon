using Matmon.Core.Domain;
using Matmon.Core.Sample;

namespace Matmon.Host.Services;

public enum ChangePasswordResult { Success, WrongCurrent, TooShort, NotFound, NotAllowed }

/// <summary>A TOTP enrollment in progress: the Base32 secret (for manual entry) + the otpauth URI (for the QR).</summary>
public sealed record TotpEnrollmentInfo(string SecretBase32, string OtpauthUri);

public interface IMonitoringWorkspaceStore
{
    MonitoringWorkspaceSnapshot Workspace { get; }

    IReadOnlyList<MonitoringElement> GetAllElements();

    IReadOnlyList<MonitoringTemplate> GetAllTemplates();

    IReadOnlyList<MatmonUser> GetUsers();

    /// <summary>Comma-joined e-mails of enabled users matching a built-in receiver's role filter (All users /
    /// admins / operators). Empty if the id is not a built-in receiver.</summary>
    string ResolveBuiltInRecipients(Guid receiverId);

    MatmonUser? FindUser(Guid userId);

    MatmonUser? ValidateUser(string username, string password);

    /// <summary>True when no account has been provisioned yet and the first-run setup must run.</summary>
    bool IsSetupRequired();

    /// <summary>Creates the first admin account (e-mail + password) and marks setup completed.</summary>
    MatmonUser CompleteInitialSetup(string email, string password);

    /// <summary>First-run setup WITH a Matmon Cloud account: the account that connected this instance becomes its first
    /// administrator, without a local password (it signs in through the cloud).</summary>
    MatmonUser CompleteInitialSetupWithCloud(string email);

    /// <summary>The recovery file in the data folder: creates or resets a LOCAL administrator (enabled, this password, no
    /// second factor) and completes a setup that has not happened yet. No e-mail = the first administrator there is.</summary>
    MatmonUser ApplyRecoveryAdmin(string? email, string password);

    /// <summary>Switches the user's local password off (they sign in through Matmon Cloud from then on) - only for an
    /// account that is cloud-linked while the cloud link is there, and with the current password.</summary>
    RemovePasswordResult RemoveOwnPassword(Guid userId, string currentPassword);

    /// <summary>Whether any enabled account can sign in with a local password.</summary>
    bool AnyLocalSignIn();

    /// <summary>Whether any enabled ADMINISTRATOR can sign in with a local password (the way in when the cloud is gone).</summary>
    bool AnyLocalAdminSignIn();

    MatmonUser CreateUser(string username, string password, MatmonUserRole role);

    /// <summary>Find-or-create a user for a "Sign in with Matmon Cloud" identity (SSO). Existing accounts win.</summary>
    MatmonUser UpsertCloudUser(string email, MatmonUserRole role);

    /// <summary>Find-or-create the ONE shared user for remote access as the managing partner or as Matmon Support (<see cref="RemoteAccess"/>).</summary>
    MatmonUser UpsertRemoteAccessUser(string key, string displayName, MatmonUserRole role, string? personEmail);

    /// <summary>Whether the user has a local password set (SSO-only accounts start without one).</summary>
    bool HasLocalPassword(Guid userId);

    /// <summary>
    /// Self-service: set/change the signed-in user's own local password. If they already have one, the
    /// current password must be supplied; SSO-only accounts (no password) may set one for offline login.
    /// </summary>
    ChangePasswordResult ChangeOwnPassword(Guid userId, string? currentPassword, string newPassword);

    // --- Two-factor (TOTP) ---
    /// <summary>Generate + store an (encrypted) secret and return it + the otpauth URI for the QR. 2FA stays OFF
    /// until <see cref="ConfirmTotp"/> succeeds.</summary>
    TotpEnrollmentInfo? BeginTotpEnrollment(Guid userId, string issuer);
    /// <summary>Re-derive the QR/manual key for a not-yet-confirmed enrollment (re-show the same secret).</summary>
    TotpEnrollmentInfo? GetPendingTotpEnrollment(Guid userId, string issuer);
    /// <summary>Confirm enrollment with an authenticator code; enables 2FA.</summary>
    bool ConfirmTotp(Guid userId, string code);
    /// <summary>Verify a TOTP code for an enrolled user (login).</summary>
    bool VerifyTotp(Guid userId, string code);
    /// <summary>Turn 2FA off + clear the secret. The CALLER authorizes first (TOTP or e-mailed code).</summary>
    bool DisableTotp(Guid userId);
    /// <summary>The user's e-mail for a login/disable fallback code, or null.</summary>
    string? GetUserEmail(Guid userId);

    bool UpdateUser(Guid userId, string username, MatmonUserRole role, bool isEnabled, string? password);

    bool DeleteUser(Guid userId);

    IReadOnlyList<MonitoringMap> GetMaps();

    MonitoringMap? FindMap(Guid id);

    MonitoringMap? FindMapByPublicToken(string publicToken);

    /// <summary>Creates a map from a draft (Name/Description/aspect/fit/rotate/pagination/PublicEnabled/
    /// ShowSlideHeaders/Slides are read from it; Id/PublicToken/CreatedUtc/UpdatedUtc are assigned by the store).</summary>
    MonitoringMap CreateMap(MonitoringMap draft);

    /// <summary>Applies a draft's editable fields onto the existing map with id <paramref name="mapId"/> - see <see cref="CreateMap"/>.</summary>
    bool UpdateMap(Guid mapId, MonitoringMap draft);

    string RotateMapPublicToken(Guid mapId);

    /// <summary>The saved reports, by name.</summary>
    IReadOnlyList<ReportDefinition> GetReports();

    ReportDefinition? FindReport(Guid id);

    /// <summary>Creates or updates a report (its send bookkeeping is kept). Throws <see cref="InvalidOperationException"/>
    /// with a reason in words when it is refused.</summary>
    ReportDefinition SaveReport(ReportDefinition report);

    bool DeleteReport(Guid id);

    /// <summary>Records a scheduled send (a failed one too, so a broken report does not retry every minute).</summary>
    void MarkReportSent(Guid id, DateTimeOffset sentUtc, bool failed, string result);

    /// <summary>The workspace's display time zone (reports), else the machine's.</summary>
    TimeZoneInfo ReportZone();

    /// <summary>A sensor's observations in [from, to], oldest first, at most <paramref name="maxCount"/> (the newest).</summary>
    IReadOnlyList<SensorObservation> GetSensorObservationsBetween(Guid sensorId, DateTimeOffset fromUtc, DateTimeOffset toUtc, int maxCount);

    IReadOnlyList<StatusPage> GetStatusPages();

    StatusPage? FindStatusPage(Guid id);

    /// <summary>Only a page whose public link is switched on.</summary>
    StatusPage? FindStatusPageByPublicToken(string? token);

    /// <summary>Creates or updates a page's settings and components (the token and the incidents are kept). Throws
    /// <see cref="InvalidOperationException"/> with a reason in words when the page is refused.</summary>
    StatusPage SaveStatusPage(StatusPage page);

    bool DeleteStatusPage(Guid id);

    string? RotateStatusPageToken(Guid id);

    StatusIncident PostStatusIncident(Guid pageId, string title, StatusIncidentImpact impact, IEnumerable<Guid> componentIds, StatusIncidentPhase phase, string message, string? by);

    bool AddStatusIncidentUpdate(Guid pageId, Guid incidentId, StatusIncidentPhase phase, string message, string? by);

    bool DeleteStatusIncident(Guid pageId, Guid incidentId);

    /// <summary>The daily state counts of these sensors from <paramref name="fromDay"/> on (status page bars).</summary>
    IReadOnlyList<SensorDailyState> GetDailyStates(IReadOnlyCollection<Guid> sensorIds, DateOnly fromDay);

    bool DeleteMap(Guid mapId);

    ProbeElement? FindProbeByProbeId(string probeId);

    /// <summary>The probe or agent host reporting under this id (live reference); null when none does.</summary>
    MonitoringContainerElement? FindRunnerByProbeId(string probeId);

    /// <summary>The primary (root) probe's configured discovery subnets (CIDR strings).</summary>
    IReadOnlyList<string> GetPrimaryProbeSubnets();

    /// <summary>Adds a CIDR subnet to the primary probe (no-op if blank or already present).</summary>
    void AddPrimaryProbeSubnet(string cidr);

    /// <summary>Removes a CIDR subnet from the primary probe.</summary>
    void RemovePrimaryProbeSubnet(string cidr);

    MonitoringElement? FindElement(Guid id);

    /// <summary>
    /// Runs <paramref name="mutate"/> against the live element under the store lock, then queues a
    /// save. Race-free alternative to <see cref="FindElement"/> + mutate + <see cref="Save"/>.
    /// Returns false if the id is unknown.
    /// </summary>
    bool UpdateElement(Guid id, Action<MonitoringElement> mutate);

    /// <summary>
    /// Resolves a target token (an element id, or a <c>tag:&lt;name&gt;</c> tag) to the set of
    /// sensors it points at: the element's subtree sensors, or every sensor whose effective
    /// tags include that tag. Empty for an empty/unknown token.
    /// </summary>
    IReadOnlyList<SensorElement> ResolveTargetSensors(string? targetToken);

    MonitoringTemplate? FindTemplate(Guid id);

    /// <summary>Template counterpart of <see cref="UpdateElement"/>: mutation runs under the store lock.</summary>
    bool UpdateTemplate(Guid id, Action<MonitoringTemplate> mutate);

    /// <summary>
    /// Resolves lineage, effective settings and target for a sensor atomically under the store lock,
    /// returning a detached snapshot for execution. Null if the id is not a sensor.
    /// </summary>
    SensorExecutionPlan? GetSensorExecutionPlan(Guid sensorId);

    /// <summary>The sensor-definition catalog (lightweight; avoids cloning the whole workspace).</summary>
    IReadOnlyList<SensorDefinition> GetSensorDefinitions();

    /// <summary>
    /// Walks an element's lineage to its owning <see cref="ProbeElement"/> and returns that probe's id
    /// when it is a REMOTE probe (has a parent), or null for the local primary root / unknown element.
    /// Used to route an on-demand run for a not-yet-saved sensor by its selected parent. Pass the sensor type when it
    /// is known: a type only the primary can run (<see cref="SensorPlacement"/>) has no remote owner, whatever probe
    /// it is placed under.
    /// </summary>
    string? ResolveOwningRemoteProbeId(Guid elementId, string? sensorTypeKey = null);

    /// <summary>
    /// A fully detached workspace snapshot with a deep-cloned element tree and templates - for
    /// consumers (the dashboard) that walk the whole tree and must not race concurrent edits.
    /// </summary>
    MonitoringWorkspaceSnapshot GetWorkspaceClone();

    NotificationSender? FindNotificationSender(Guid id);

    NotificationReceiver? FindNotificationReceiver(Guid id);

    NotificationRule? FindNotificationRule(Guid id);

    /// <summary>Acknowledges an open alert; <paramref name="note"/> (optional) goes into the event "Alert acknowledged by ...: note".</summary>
    bool AcknowledgeAlert(Guid alertId, string? acknowledgedBy = null, string? note = null);

    /// <summary>Mute an element's alerting (acknowledge + suppress re-opening). Null <paramref name="duration"/> = permanent.</summary>
    void MuteElementAlerts(Guid elementId, TimeSpan? duration, string? mutedBy);

    /// <summary>Lift an element's mute so it can alarm again. Returns false when it wasn't muted.</summary>
    bool UnmuteElement(Guid elementId, string? by);

    /// <summary>Records that escalation step <paramref name="step"/> of a rule went out for an alert - false when it already
    /// had (so two callers never both send it) or the alert is gone. Persisted with the alert.</summary>
    bool TryMarkAlertEscalated(Guid alertId, Guid ruleId, int step, DateTimeOffset now);

    /// <summary>The currently-muted elements (expired mutes pruned), for the Alerts page.</summary>
    IReadOnlyList<AlertMuteInfo> GetActiveAlertMutes();

    /// <summary>The sensor this sensor depends on (inherited, never itself, never through a loop), whether it is down and
    /// whether it holds this sensor right now - null when there is none.</summary>
    MonitoringDependencyInfo? GetDependency(Guid sensorId);

    /// <summary>What an element would depend on if it set nothing itself (its parents' setting) - the editor's "inherit".</summary>
    MonitoringDependencyInfo? GetInheritedDependency(Guid elementId);

    /// <summary>Why <paramref name="dependencySetting"/> cannot be the element's dependency (not a sensor, itself, a loop) -
    /// null when it can (or when it is "inherit" / "none").</summary>
    string? DescribeDependencyProblem(Guid elementId, Guid? dependencySetting);

    /// <summary>A user's browsers with notifications switched on (newest first).</summary>
    IReadOnlyList<PushDevice> GetPushDevices(Guid userId);

    int CountPushDevices();

    /// <summary>Adds (or takes over, by its push address) a browser's subscription for a user; throws with the reason when the
    /// subscription is not usable. At most <c>MaxPushDevicesPerUser</c> per user - the oldest go.</summary>
    PushDevice RegisterPushDevice(Guid userId, string endpoint, string p256dh, string auth, string? name);

    /// <summary>Forgets a device - only the user's own when <paramref name="userId"/> is given.</summary>
    bool RemovePushDevice(Guid deviceId, Guid? userId);

    PushDevice? FindPushDevice(Guid deviceId);

    void MarkPushDeviceUsed(Guid deviceId, DateTimeOffset when);

    /// <summary>The devices a browser-notification rule reaches: a built-in user group's members', or those of the users with
    /// the given e-mail addresses.</summary>
    IReadOnlyList<PushDevice> ResolvePushDevices(Guid? builtInReceiverId, string? emailTargets);

    /// <summary>An app signed in by device sign-in (<c>/api/app/v1</c>) for an enabled user: the record and its token, which is
    /// handed out once. At most <c>MaxAppDevicesPerUser</c> per user - the oldest go. Throws for an unknown or disabled user.</summary>
    AppDeviceIssue CreateAppDevice(Guid userId, string? name, string? client);

    /// <summary>A user's signed-in apps (newest first).</summary>
    IReadOnlyList<AppDevice> GetAppDevices(Guid userId);

    int CountAppDevices();

    /// <summary>Disconnects an app - only the user's own when <paramref name="userId"/> is given.</summary>
    bool RemoveAppDevice(Guid deviceId, Guid? userId);

    /// <summary>Checks an app token (<c>mma_...</c>, constant-time against every stored hash): Ok with the app and its enabled
    /// user, Missing, or Invalid (unknown token, or its user is disabled / deleted). Records the use at most every 10 min.</summary>
    AppDeviceCheck CheckAppDeviceToken(string? secret);

    /// <summary>The push sensor a token belongs to (constant-time compare), or null.</summary>
    PushSensorTarget? FindPushSensor(string token);

    /// <summary>Every maintenance window (one-time windows that ended over 30 days ago are tidied away).</summary>
    IReadOnlyList<MaintenanceWindow> GetMaintenanceWindows();

    MaintenanceWindow? FindMaintenanceWindow(Guid id);

    /// <summary>Creates or updates a window; throws <see cref="InvalidOperationException"/> with the reason when it is not valid.</summary>
    MaintenanceWindow SaveMaintenanceWindow(MaintenanceWindow window);

    bool DeleteMaintenanceWindow(Guid id);

    /// <summary>The maintenance window that covers an element right now (the one ending last), or null.</summary>
    MaintenanceStatus? GetActiveMaintenance(Guid elementId, DateTimeOffset now);

    bool IsInMaintenance(Guid elementId, DateTimeOffset now);

    /// <summary>The zone a window's wall-clock times are in (its own, else the workspace's display zone).</summary>
    TimeZoneInfo MaintenanceZone(MaintenanceWindow window);

    /// <summary>Cheap counts of the persisted active alerts (open vs. acknowledged, plus the error/warning severity split) - no snapshot clone.</summary>
    (int Open, int Acknowledged, int Error, int Warning) GetActiveAlertCounts();

    /// <summary>How many sensors are paused - counted under the lock, without cloning the tree (the menu's alert status polls it).</summary>
    int CountPausedSensors();

    void RecordSensorObservation(
        Guid sensorId,
        SensorExecutionResult result,
        DateTimeOffset timestampUtc,
        MonitoringSettings? settings = null,
        string? executedByProbeId = null,
        string? executedByProbeName = null);

    /// <summary>
    /// Records a result a probe POSTed, unless the sensor already has one stamped within
    /// <paramref name="duplicateTolerance"/> of it - a probe that did not see the answer to its POST (a timeout, a
    /// dropped connection) sends the same batch again, and every result of it used to be stored, evented and
    /// alert-synced a second time. False = it was such a repeat and nothing was recorded.
    /// </summary>
    bool RecordProbeObservation(
        Guid sensorId,
        SensorExecutionResult result,
        DateTimeOffset timestampUtc,
        TimeSpan duplicateTolerance,
        MonitoringSettings? settings,
        string? executedByProbeId,
        string? executedByProbeName);

    IReadOnlyList<SensorObservation> GetSensorHistory();

    IReadOnlyList<SensorObservation> GetSensorHistory(Guid sensorId, TimeSpan? window = null, int? maxCount = null);

    IReadOnlyDictionary<Guid, SensorObservation> GetLatestSensorObservations();

    /// <summary>The single most recent observation for a sensor (O(1) cache read), or null.</summary>
    SensorObservation? GetLatestObservation(Guid sensorId);

    /// <summary>Actual stored raw-observation count per sensor (the "log length").</summary>
    IReadOnlyDictionary<Guid, int> GetSensorObservationCounts();

    IReadOnlyDictionary<Guid, SensorObservation[]> GetRecentSensorHistoryBySensor(TimeSpan window, int maxPerSensor);

    IReadOnlyList<MonitoringEvent> GetEvents(int take = 500);

    /// <summary>The most recent events of one element, newest first (the sensor page's status history).</summary>
    IReadOnlyList<MonitoringEvent> GetElementEvents(Guid elementId, int take = 5000);

    /// <summary>A page of events, newest first - of one element or all - strictly before <paramref name="beforeUtc"/> when given.</summary>
    IReadOnlyList<MonitoringEvent> GetEventsPage(Guid? elementId, DateTimeOffset? beforeUtc, int take);

    /// <summary>The alerts (open and the kept history) of one element, cloned.</summary>
    IReadOnlyList<MonitoringAlert> GetElementAlerts(Guid elementId);

    /// <summary>One page of a sensor's checks, newest first, optionally only those in <paramref name="states"/>.</summary>
    IReadOnlyList<SensorObservation> GetSensorObservationPage(Guid sensorId, IReadOnlyCollection<SensorState>? states, int skip, int take);

    /// <summary>How many checks of the sensor are stored, per state.</summary>
    IReadOnlyDictionary<SensorState, int> GetSensorObservationStateCounts(Guid sensorId);

    IReadOnlyList<SensorStatisticsBucket> GetSensorStatistics(Guid sensorId);

    /// <summary>Only the buckets at or after <paramref name="fromUtc"/> - pushed into the SQL rather than
    /// filtered in C#, because the unwindowed read pulls every bucket a sensor ever had across every channel
    /// and a wallboard SLA tile does this per tile, per render.</summary>
    IReadOnlyList<SensorStatisticsBucket> GetSensorStatistics(Guid sensorId, DateTimeOffset fromUtc);

    /// <summary>
    /// Recomputes recent statistics buckets from raw observations and applies
    /// telemetry retention. Invoked periodically by the rollup service.
    /// </summary>
    TelemetryMaintenanceResult RunTelemetryMaintenance(DateTimeOffset nowUtc);

    StorageTelemetryOverview GetStorageTelemetryOverview();

    StorageCleanupResult CleanupStorage(StorageCleanupScope scope, int olderThanDays);

    IReadOnlyList<WorkspaceBackupJob> GetBackupJobs();

    WorkspaceBackupJob? FindBackupJob(Guid jobId);

    WorkspaceBackupJob CreateBackupJob(WorkspaceBackupJob job);

    bool UpdateBackupJob(WorkspaceBackupJob job);

    /// <summary>Records a run of a job whose snapshot went to Matmon.Cloud or an SMB share (schedule + status, no local file).</summary>
    void RecordRemoteBackupJobRun(Guid jobId, bool success, string message, long? bytes);

    bool DeleteBackupJob(Guid jobId);

    IReadOnlyList<WorkspaceBackupSnapshotInfo> GetBackupSnapshots(int take = 50);

    WorkspaceBackupSnapshotInfo? FindBackupSnapshot(string fileName);

    WorkspaceBackupSnapshotDetails? FindBackupSnapshotDetails(string fileName);

    Stream? OpenBackupSnapshotReadStream(string fileName);

    WorkspaceBackupSnapshotInfo ImportBackupSnapshot(Stream content, string originalFileName);

    WorkspaceBackupSnapshotInfo RunBackupJob(Guid jobId, string? reason = null);

    /// <summary>Record the outcome of a Cloud-destination backup job run (the push is done by the scheduler; the
    /// store just advances the schedule + stamps status). No local snapshot is written.</summary>
    void RecordCloudBackupJobRun(Guid jobId, bool success, string message, long? bytes);

    WorkspaceBackupRestoreResult RestoreBackupSnapshot(string fileName, WorkspaceBackupSection sections, string? passphrase = null);

    /// <summary>Serialize a backup package to bytes in memory (for uploading to the cloud), no disk artifact.
    /// A non-empty <paramref name="passphrase"/> seals the secrets with a portable key so they restore on any instance.</summary>
    byte[] CreateBackupBytes(WorkspaceBackupSection sections, string? reason = null, string? passphrase = null, bool compress = false);

    /// <summary>Restore from an in-memory backup blob (e.g. downloaded from the cloud). A passphrase is required
    /// when the backup was sealed portable; it recovers the credentials, which are then re-encrypted locally.</summary>
    WorkspaceBackupRestoreResult RestoreBackupBytes(byte[] blob, WorkspaceBackupSection sections, string? passphrase = null);

    ProbeElement CreateProbe(Guid? parentId, string name, string? description);

    FolderElement CreateFolder(Guid parentId, string name, string? description);

    HostElement CreateHost(Guid parentId, string name, string address, string? description);

    SensorElement CreateSensor(
        Guid parentId,
        string name,
        string sensorTypeKey,
        string target,
        string? description,
        MonitoringSettings? settings = null);

    MonitoringTemplate CreateTemplate(string name, MonitoringTemplateScope targetKind, Guid? parentTemplateId);

    NotificationSender CreateNotificationSender(string name);

    /// <summary>True when at least one e-mail notification sender is configured.</summary>
    bool HasEmailNotifications();

    /// <summary>Creates an e-mail sender + receiver + a Warning/Critical rule in one go (setup wizard).</summary>
    void ConfigureEmailNotifications(string smtpHost, int? smtpPort, string? username, string? password, bool useSsl, string fromEmail, string toEmail);

    /// <summary>The scheduled e-mail summary-report settings (a detached clone).</summary>
    SummaryReportSettings GetSummaryReportSettings();

    /// <summary>Persists the user-set summary-report settings (preserving the runtime last-sent timestamp).</summary>
    void UpdateSummaryReportSettings(SummaryReportSettings settings);

    /// <summary>Records that the scheduled summary report was sent at the given time.</summary>
    void MarkSummaryReportSent(DateTimeOffset sentUtc);

    /// <summary>The syslog receiver's settings (a detached, normalised copy). Off by default.</summary>
    /// <summary>System > Updates: automatic updates and their window. Instance-bound, never in a backup.</summary>
    /// <summary>The Local Program allow-list kept on the instance (System > General); the environment variable counts on top.</summary>
    /// <summary>Whether the MCP server (/api/mcp) is switched on (System > API tokens; off by default).</summary>
    bool IsMcpEnabled();

    void SetMcpEnabled(bool enabled);

    /// <summary>The address public links are built from: the one an admin set, and the one last seen directly.</summary>
    (string? Configured, string? Remembered) GetPublicAddress();

    /// <summary>Sets (or with null/empty clears) the instance's public address; returns why it was refused, else null.</summary>
    string? SetPublicBaseUrl(string? url);

    /// <summary>Remembers the address the instance was just opened at directly (saved only when it changes).</summary>
    void RememberDirectOrigin(string origin);

    IReadOnlyList<string> GetAllowedProgramPaths();

    void SetAllowedProgramPaths(IEnumerable<string> paths);

    /// <summary>System > Backup > Settings, WITHOUT the passphrase itself (only whether one is set).</summary>
    WorkspaceBackupSettings GetBackupSettings();

    /// <summary>The backup passphrase, for whoever builds or reads a package; null when none is set.</summary>
    string? GetBackupPassphrase();

    /// <summary>Sets the backup passphrase (at least <c>MinPortablePassphraseLength</c> characters); null or empty removes it.</summary>
    void SetBackupPassphrase(string? passphrase);

    void SetPreUpdateBackup(PreUpdateBackupMode mode);

    /// <summary>The nightly cloud backup (a cloud job) switched on or off; creates it when there is none.</summary>
    void SetNightlyCloudBackup(bool enabled);

    bool HasNightlyCloudBackup();

    Matmon.Host.Services.SelfUpdate.SelfUpdateSettings GetSelfUpdateSettings();

    void UpdateSelfUpdateSettings(Matmon.Host.Services.SelfUpdate.SelfUpdateSettings settings);

    /// <summary>How the last self-update ended (read back from the updater and kept, so it survives the restart it causes).</summary>
    Matmon.Host.Services.SelfUpdate.SelfUpdateOutcome? GetSelfUpdateOutcome();

    void RecordSelfUpdateOutcome(Matmon.Host.Services.SelfUpdate.SelfUpdateOutcome outcome);

    Matmon.Core.Syslog.SyslogSettings GetSyslogSettings();

    /// <summary>Stores the settings, pulled into their legal ranges. The receiver notices within seconds.</summary>
    void UpdateSyslogSettings(Matmon.Core.Syslog.SyslogSettings settings);

    /// <summary>The SNMP trap receiver's settings (a detached, normalised copy). Off by default.</summary>
    Matmon.Core.SnmpTraps.SnmpTrapSettings GetSnmpTrapSettings();

    /// <summary>Stores the trap receiver's settings; the receiver notices within seconds.</summary>
    void UpdateSnmpTrapSettings(Matmon.Core.SnmpTraps.SnmpTrapSettings settings);

    /// <summary>Which plugin runs where (System > Plugins) - detached clones.</summary>
    IReadOnlyList<PluginAssignment> GetPluginAssignments();

    /// <summary>The assignments of the probe with this probe id (what it is told to run); empty for an unknown probe.</summary>
    IReadOnlyList<PluginAssignment> GetPluginAssignmentsForProbe(string probeId);

    /// <summary>Adds or replaces (by id) an assignment. Throws for a probe element that does not exist.</summary>
    PluginAssignment SavePluginAssignment(PluginAssignment assignment);

    bool DeletePluginAssignment(Guid id);

    /// <summary>This instance's persisted Matmon.Cloud link credentials (a detached clone).</summary>
    CloudConnectionState GetCloudConnection();

    /// <summary>Persists the Matmon.Cloud link credentials (after registering).</summary>
    void UpdateCloudConnection(CloudConnectionState state);

    /// <summary>UI-managed cloud link settings (a detached clone; token not exposed as plaintext).</summary>
    CloudConnectionSettings GetCloudConnectionSettings();

    /// <summary>The unprotected instance token for the cloud link (service use); null if none.</summary>
    string? GetCloudConnectionToken();

    /// <summary>Connect/save the cloud link from the UI (a blank token keeps the stored one).</summary>
    void SetCloudConnectionSettings(string? url, string? instanceId, string? token, bool enabled);

    /// <summary>Disconnect the cloud link from the UI (disable + drop token; env no longer re-links).</summary>
    void DisconnectCloud();

    /// <summary>Master switch for cloud alert relay. Enabling provisions/enables the built-in "Matmon Cloud"
    /// sender (recipients come from the rule's receiver); disabling turns that sender off.</summary>
    void SetCloudRelaySettings(bool relayAlerts);

    /// <summary>Enable/disable Full Access (the outbound UI tunnel).</summary>
    void SetCloudFullAccess(bool enabled);

    /// <summary>Set the cloud heartbeat cadence (seconds); null clears the override (env/default fallback).
    /// Values below the 15s floor are raised to 15.</summary>
    void SetCloudHeartbeatInterval(int? seconds);

    /// <summary>The last cloud-issued license token (verified offline); null if none.</summary>
    string? GetLicenseToken();

    /// <summary>Caches the cloud-issued license token.</summary>
    void SetLicenseToken(string? token, bool persistImmediately = false);

    /// <summary>The managing service partner (name/contact + branding) cached from the cloud; null if none fetched.</summary>
    ServicePartnerInfo? GetServicePartnerInfo();

    /// <summary>Just the partner brand accent colour (no logo clone), for the per-render layout accent override.</summary>
    string? GetServicePartnerBrandColor();

    /// <summary>Just the managing partner's display name (no logo clone), for the per-render sidebar "Managed by" line.</summary>
    string? GetServicePartnerName();

    /// <summary>White-label product name (no logo clone), or null; when set it replaces "Matmon" in the sidebar/login/title.</summary>
    string? GetServicePartnerProductName();

    /// <summary>Whether a partner logo is available (no clone), so the layout only emits the logo img when one exists.</summary>
    bool GetServicePartnerHasLogo();

    /// <summary>Whether the partner logo is an OEM lockup (show alone; don't stack the product name beneath it).</summary>
    bool GetServicePartnerLogoIsOem();

    /// <summary>White-label slogan (no logo clone), or null.</summary>
    string? GetServicePartnerSlogan();

    /// <summary>Partner secondary accent colour (no logo clone), or null.</summary>
    string? GetServicePartnerSecondaryColor();

    /// <summary>Partner sidebar layout (0 = logo top/name below, 1 = logo left/name right); 0 when none.</summary>
    int GetServicePartnerSidebarStyle();

    /// <summary>Whether a partner small logo (favicon) is available (no clone).</summary>
    bool GetServicePartnerHasSmallLogo();

    /// <summary>The partner small-logo bytes + MIME for the favicon endpoint, or null when suppressed / none.</summary>
    (byte[] Bytes, string ContentType)? GetServicePartnerSmallLogo();

    /// <summary>The partner logo bytes + MIME for the branding-logo endpoint, or null when suppressed / none.</summary>
    (byte[] Bytes, string ContentType)? GetServicePartnerLogo();

    /// <summary>Whether the partner has its own logo for dark mode.</summary>
    bool GetServicePartnerHasDarkLogo();

    /// <summary>The partner's dark-mode logo; null when none or branding is suppressed.</summary>
    (byte[] Bytes, string ContentType)? GetServicePartnerDarkLogo();

    /// <summary>Caches the cloud-reported service partner.</summary>
    void SetServicePartnerInfo(ServicePartnerInfo? info);

    /// <summary>The admin-configured system display timezone (IANA id); null = server local.</summary>
    string? GetDisplayTimeZoneId();

    /// <summary>Set the system default display timezone (IANA id, or null to clear).</summary>
    void SetDisplayTimeZoneId(string? timeZoneId);

    /// <summary>Set a user's per-user display-timezone override (IANA id, or null to clear).</summary>
    bool SetUserTimeZone(Guid userId, string? timeZoneId);

    NotificationReceiver CreateNotificationReceiver(string name);

    NotificationRule CreateNotificationRule(string name);

    bool DeleteElement(Guid id);

    bool DeleteTemplate(Guid id);

    /// <summary>Adds templates read from a template file (<see cref="TemplateTransfer.Read"/>): new ids, parents first.
    /// A parent that is not among them and not on this instance is dropped.</summary>
    /// <paramref name="storeSlug"/> / <paramref name="storeVersion"/> = the template store set and version they came from (remembered
    /// on each template, so a newer version can be pointed out and applied with <see cref="UpdateTemplatesFromStore"/>).
    IReadOnlyList<MonitoringTemplate> ImportTemplates(IReadOnlyList<MonitoringTemplate> templates, string? storeSlug = null, string? storeVersion = null);

    /// <summary>
    /// Brings the templates added from store set <paramref name="storeSlug"/> to a newer version IN PLACE: a template of the set is
    /// matched by name and keeps its id (so its sensors' origin stays), its name and the credential values / secret parameters filled
    /// in here; a template new in the set is added; one the set no longer has is left alone and named. Sensors made from them are not
    /// changed (copy model - "Restore from template" applies the new values).
    /// </summary>
    TemplateStoreUpdateResult UpdateTemplatesFromStore(string storeSlug, string? storeVersion, IReadOnlyList<MonitoringTemplate> templates);

    /// <summary>A template file imported with "update templates that have the same name": each template of the file whose name
    /// exists here updates that template in place (same id, name and filled-in secrets); the others are added.</summary>
    TemplateStoreUpdateResult UpdateTemplatesByName(IReadOnlyList<MonitoringTemplate> templates);

    /// <summary>The parameter keys the sensor types declare secret - what a template export leaves out.</summary>
    IReadOnlySet<string> GetSecretParameterKeys();

    bool DeleteNotificationSender(Guid id);

    bool DeleteNotificationReceiver(Guid id);

    bool DeleteNotificationRule(Guid id);

    bool MoveElement(Guid elementId, Guid newParentId);

    bool MoveElementBefore(Guid elementId, Guid siblingId);

    bool MoveElementAfter(Guid elementId, Guid siblingId);

    /// <summary><paramref name="by"/>: the user who did it, recorded on the Paused / Resumed event.</summary>
    bool SetSensorPaused(Guid sensorId, bool paused, string? by = null);

    /// <summary>Pauses/resumes an element and every sensor in its subtree; returns the number changed.</summary>
    int SetElementPaused(Guid elementId, bool paused, string? by = null);

    void SyncAlerts(IEnumerable<MonitoringAlertCandidate> activeAlerts, DateTimeOffset now);

    string RotateProbeToken(Guid probeId);

    bool TryValidateProbe(string probeId, string? probeToken);

    /// <summary>Issues a single-use agent enrolment code (returned once, stored only as a hash).</summary>
    /// <param name="parentElementId">Where a NEW agent host is created (a probe or a folder); null = under the primary.</param>
    /// <param name="hostElementId">An existing host the agent becomes (it stays where it is). A host that already has an agent
    /// is re-enrolled: a new token, everything else kept.</param>
    AgentEnrollmentIssue CreateAgentEnrollment(string? name, TimeSpan validity, string? createdBy, Guid? parentElementId = null, Guid? hostElementId = null);

    /// <summary>The probe an agent installed with this code talks through: the nearest probe above its place (the primary or a
    /// remote probe, which relays).</summary>
    ProbeElement? FindAgentRelayProbe(AgentEnrollment enrollment);

    /// <summary>Unexpired, unused codes - expired ones are pruned on the way.</summary>
    IReadOnlyList<AgentEnrollment> GetPendingAgentEnrollments();

    /// <summary>Creates an API token; throws <see cref="InvalidOperationException"/> with the reason when it cannot be made. The secret is in the answer only.</summary>
    ApiTokenIssue CreateApiToken(string name, IEnumerable<string> scopes, DateTimeOffset? expiresUtc, string? createdBy);

    IReadOnlyList<ApiToken> GetApiTokens();

    bool RevokeApiToken(Guid id);

    bool DeleteApiToken(Guid id);

    /// <summary>Whether a presented secret is a usable token with this scope (and records its use).</summary>
    ApiTokenCheck CheckApiToken(string? secret, string scope, string? remoteAddress);

    bool RevokeAgentEnrollment(Guid enrollmentId);

    /// <summary>Whether a code is currently valid, WITHOUT consuming it - lets the install recipe download
    /// the agent binary with the same code it is about to enrol with.</summary>
    bool IsAgentEnrollmentCodeValid(string? code);

    /// <summary>The pending enrolment a valid code belongs to (not consumed); null for a wrong, used or expired code.</summary>
    AgentEnrollment? FindAgentEnrollmentByCode(string? code);

    /// <summary>
    /// Consumes a code: gives a host the agent identity - a new host, or the existing one the code names (a host that
    /// already has an agent gets a new token). Wrong, used, expired and orphaned codes are all <see cref="AgentEnrollmentStatus.Invalid"/>,
    /// deliberately indistinguishable. No licence check: agents are not probes in the licence model.
    /// </summary>
    /// <param name="operatingSystem">What the agent reported (e.g. "Microsoft Windows 10.0.26200"); picks its baseline sensors.</param>
    AgentEnrollmentResult RedeemAgentEnrollment(string? code, string? hostName, string? operatingSystem = null, string? machineId = null);

    /// <summary>Creates a rollout key (one secret for many machines, each approved by an admin). Throws <see cref="InvalidOperationException"/> with the reason.</summary>
    AgentRolloutKeyIssue CreateAgentRolloutKey(string name, Guid? parentElementId, DateTimeOffset? expiresUtc, int? maxDevices, string? createdBy);

    IReadOnlyList<AgentRolloutKey> GetAgentRolloutKeys();

    bool RevokeAgentRolloutKey(Guid keyId);

    /// <summary>Removes a revoked or expired key from the list.</summary>
    bool DeleteAgentRolloutKey(Guid keyId);

    /// <summary>Whether a rollout key is usable (not consumed by asking).</summary>
    bool IsAgentRolloutKeyValid(string? secret);

    /// <summary>The usable (not revoked, not expired) rollout key a secret belongs to.</summary>
    AgentRolloutKey? FindAgentRolloutKey(string? secret);

    /// <summary>A machine enrolling with a rollout key: it gets an identity and waits for approval. Null for a wrong, revoked or
    /// expired key, a key whose machine limit is reached, or when too many machines wait already.</summary>
    PendingAgent? EnrollWithRolloutKey(string? secret, string? hostName, string? operatingSystem, string? agentVersion, string? machineId, string? remoteAddress);

    IReadOnlyList<PendingAgent> GetPendingAgents();

    bool IsPendingAgent(string? probeId, string? probeToken);

    /// <summary>Makes a waiting machine a host (or re-enrols the host it replaces) with the identity it already holds.</summary>
    AgentApproval ApprovePendingAgent(Guid pendingId);

    bool RejectPendingAgent(Guid pendingId);

    /// <summary>Moves an agent's identity to another host (the machine it sits on); its own machine sensors go with it. Null
    /// when done, else the reason in words.</summary>
    string? RebindAgentHost(Guid agentHostId, Guid hostElementId);

    void Save();
}

/// <summary>A freshly issued enrolment and its code - the only time the code exists in the clear.</summary>
public sealed record AgentEnrollmentIssue(AgentEnrollment Enrollment, string Code);

/// <summary>What an agent receives for a valid code: the identity it runs under from then on.</summary>
public sealed record AgentEnrollmentRedemption(Guid ElementId, string ProbeId, string ProbeToken, string ProbeName, bool Reenrolled = false);

public enum AgentEnrollmentStatus
{
    Invalid,
    Enrolled
}

public sealed record AgentEnrollmentResult(AgentEnrollmentStatus Status, AgentEnrollmentRedemption? Redemption = null);

/// <summary>A freshly made rollout key and its secret - the only time the secret exists in the clear.</summary>
public sealed record AgentRolloutKeyIssue(AgentRolloutKey Key, string Secret);

/// <summary>The host an approved machine became, or why it could not be approved.</summary>
public sealed record AgentApproval(Guid? HostId, string? Problem);

/// <summary>A currently-muted element for the Alerts page (name/path resolved, timing for display).</summary>
/// <summary>The sensor a push address belongs to.</summary>
public sealed record PushSensorTarget(Guid SensorId, string Name, bool IsPaused);

/// <summary>A sensor's dependency as the pages show it.</summary>
public sealed record MonitoringDependencyInfo(Guid SensorId, string Name, string Path, bool IsDown, bool HoldsThisSensor);

/// <summary>The maintenance window covering an element right now.</summary>
public sealed record MaintenanceStatus(Guid WindowId, string Name, DateTimeOffset EndsUtc);

public sealed record AlertMuteInfo(
    Guid ElementId,
    string ElementName,
    string ElementPath,
    DateTimeOffset? MutedUntilUtc,
    bool IsPermanent,
    string? MutedBy);

public enum StorageCleanupScope
{
    Telemetry = 0,
    SensorHistory = 1,
    Events = 2,
    Statistics = 3,
    Everything = 4
}

public sealed record StorageTelemetryOverview(
    long SensorHistoryCount,
    long EventCount,
    long StatisticsBucketCount)
{
    public long TotalEntryCount => SensorHistoryCount + EventCount + StatisticsBucketCount;
}

public sealed record StorageCleanupResult(
    long SensorHistoryRemoved,
    long EventsRemoved,
    long StatisticsRemoved)
{
    public long TotalRemoved => SensorHistoryRemoved + EventsRemoved + StatisticsRemoved;
}
