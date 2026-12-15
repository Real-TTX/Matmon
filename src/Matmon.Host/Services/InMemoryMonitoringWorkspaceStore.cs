using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Matmon.Core.Domain;
using Matmon.Core.Sample;
using Matmon.Core.Telemetry;
using Matmon.Host.Ui;
using Microsoft.AspNetCore.DataProtection;

namespace Matmon.Host.Services;

public sealed partial class InMemoryMonitoringWorkspaceStore : IMonitoringWorkspaceStore, IDisposable
{
    private static readonly JsonSerializerOptions FileSerializerOptions = CreateSerializerOptions();
    private static readonly TimeSpan ConfigurationSaveDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan TelemetrySaveDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxDirtySaveDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BackupRefreshInterval = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();

    // When each sensor's current problem streak began (its first Warning/Critical observation since it was last fine) -
    // what an alert delay (MonitoringSettings.AlertDelaySeconds) is measured from. In memory: after a restart a streak
    // starts again, which can only delay an alert by one delay more, never raise a premature one. Guarded by _gate.
    private readonly Dictionary<Guid, DateTimeOffset> _problemSince = [];

    // "Poll this sensor now" for the dependencies (InMemoryMonitoringWorkspaceStore.AlertSuppression.cs). Optional: a store
    // without one (the unit tests) simply waits for the normal schedule.
    private readonly SensorWakeQueue? _wakeQueue;
    private readonly object _saveGate = new();
    private readonly ILogger<InMemoryMonitoringWorkspaceStore> _logger;
    private readonly IDataProtector _credentialProtector;
    private readonly MatmonAuthOptions _authOptions;
    private readonly MatmonRuntimeOptions _runtimeOptions;
    private readonly string _workspacePath;
    private readonly string _workspaceBackupPath;
    private readonly string _backupDirectoryPath;
    private readonly Timer _saveTimer;
    private readonly ITelemetryRepository _telemetry;
    private readonly MapAssetStore? _mapAssets;
    private readonly MibLibrary? _mibLibrary;

    /// <summary>The central log - optional like the pictures; a store built without one carries no syslog messages.</summary>
    private readonly ISyslogStore? _syslog;
    private readonly INotificationSink? _notificationSink;
    private WorkspaceDocument _document;
    private DateTimeOffset? _firstDirtyUtc;
    private DateTimeOffset _lastBackupUtc = DateTimeOffset.MinValue;
    private bool _saveInProgress;
    private bool _disposed;
    private long _dirtyVersion;
    private long _savedVersion;

    public InMemoryMonitoringWorkspaceStore(
        IHostEnvironment environment,
        MatmonRuntimeOptions runtimeOptions,
        MatmonAuthOptions authOptions,
        IDataProtectionProvider dataProtectionProvider,
        ITelemetryRepository telemetry,
        ILogger<InMemoryMonitoringWorkspaceStore> logger,
        INotificationSink? notificationSink = null,
        MapAssetStore? mapAssets = null,
        MibLibrary? mibLibrary = null,
        SensorWakeQueue? wakeQueue = null,
        ISyslogStore? syslog = null)
    {
        _wakeQueue = wakeQueue;
        _syslog = syslog;
        // Optional: a store built without them simply does not carry uploaded map pictures or MIB files in its
        // backups, which is the honest behaviour for the unit tests that construct it directly.
        _mapAssets = mapAssets;
        _mibLibrary = mibLibrary;
        _logger = logger;
        _authOptions = authOptions;
        _runtimeOptions = runtimeOptions;
        _telemetry = telemetry;
        _notificationSink = notificationSink;
        _credentialProtector = dataProtectionProvider.CreateProtector("Matmon.Credentials");

        var configuredPath = string.IsNullOrWhiteSpace(runtimeOptions.WorkspacePath)
            ? "data/workspace.json"
            : runtimeOptions.WorkspacePath;

        _workspacePath = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));
        _workspaceBackupPath = _workspacePath + ".bak";
        _backupDirectoryPath = ResolveBackupDirectoryPath(environment, runtimeOptions, _workspacePath);
        _saveTimer = new Timer(FlushPendingSaveFromTimer);

        _document = LoadDocument();
        HydrateCredentialBundles(_document);

        // Every one-time migration, in one ordered and numbered place - see
        // InMemoryMonitoringWorkspaceStore.Migrations.cs. What follows are INVARIANTS: they are meant to run
        // on every boot, which is exactly why they do not belong in that list.
        RunSchemaMigrations();

        EnsureSensorDefinitionCatalog();
        EnsureDefaultTemplates();
        EnsureDefaultProbeMetadata(_runtimeOptions.AutoCreateProbeSystemSensors);
        if (_runtimeOptions.ProvisionLocalDockerProbe)
        {
            EnsureDefaultDockerSecondaryProbe();
        }

        if (_runtimeOptions.ProvisionDemoSensors)
        {
            EnsureDemoLoopbackSensor();
            EnsureDefaultWindowsHealthSensor();
            EnsureDefaultProxmoxSensor();
        }

        if (!string.IsNullOrWhiteSpace(_runtimeOptions.UnifiCloudApiKey))
        {
            EnsureUnifiCloudSensor();
        }

        EnsureDefaultNotificationConfiguration();
        EnsureDefaultUsers();
        EnsureDefaultMaps(_runtimeOptions.CreateStarterMap);
        CloseAlertsOfMissingElements();
        EnsurePushTokens();
        EnsureBrowserPushSender();
        EnsureDefaultBackupJobsLocked(cloudConnected: false);
        SaveNow();
    }

    private static string ResolveBackupDirectoryPath(IHostEnvironment environment, MatmonRuntimeOptions runtimeOptions, string workspacePath)
    {
        var configuredPath = string.IsNullOrWhiteSpace(runtimeOptions.BackupPath)
            ? Path.Combine(Path.GetDirectoryName(workspacePath) ?? environment.ContentRootPath, "backups")
            : runtimeOptions.BackupPath;

        return Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));
    }

    public MonitoringWorkspaceSnapshot Workspace
    {
        get
        {
            lock (_gate)
            {
                return CreateSnapshot();
            }
        }
    }

    public IReadOnlyList<MonitoringElement> GetAllElements()
    {
        lock (_gate)
        {
            // Clone the tree once and enumerate the copy, so callers get detached, internally
            // consistent elements they can read without racing writers that mutate the live tree.
            return EnumerateElements(_document.RootProbe.Clone()).ToArray();
        }
    }

    public IReadOnlyList<MonitoringTemplate> GetAllTemplates()
    {
        lock (_gate)
        {
            return _document.Templates.Select(template => template.Clone()).ToArray();
        }
    }

    public IReadOnlyList<MatmonUser> GetUsers()
    {
        lock (_gate)
        {
            EnsureDefaultUsers();
            return _document.Users
                .OrderBy(user => user.Username, StringComparer.OrdinalIgnoreCase)
                .Select(CloneUser)
                .ToArray();
        }
    }

    /// <summary>Comma-joined e-mails of the enabled users matching a built-in receiver's role filter (All users
    /// / All admins / All operators) - the target that built-in expands to at send time.</summary>
    public string ResolveBuiltInRecipients(Guid receiverId)
    {
        var builtIn = NotificationReceiverDefaults.Find(receiverId);
        if (builtIn is null)
        {
            return string.Empty;
        }

        lock (_gate)
        {
            return string.Join(", ", _document.Users
                .Where(user => user.IsEnabled && !string.IsNullOrWhiteSpace(user.Email) && user.Email.Contains('@') && builtIn.RoleMatch(user.Role))
                .Select(user => user.Email.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase));
        }
    }

    public MatmonUser? FindUser(Guid userId)
    {
        lock (_gate)
        {
            EnsureDefaultUsers();
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            return user is null ? null : CloneUser(user);
        }
    }

    public MatmonUser? ValidateUser(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        lock (_gate)
        {
            EnsureDefaultUsers();
            var identifier = username.Trim();
            var user = _document.Users.FirstOrDefault(candidate =>
                candidate.IsEnabled &&
                (string.Equals(candidate.Username, identifier, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(candidate.Email) &&
                  string.Equals(candidate.Email, identifier, StringComparison.OrdinalIgnoreCase))));
            if (user is null || !MatmonPasswordHasher.Verify(password, user.PasswordHash))
            {
                return null;
            }

            user.LastLoginUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return CloneUser(user);
        }
    }

    public MatmonUser CreateUser(string username, string password, MatmonUserRole role)
    {
        lock (_gate)
        {
            EnsureDefaultUsers();
            var normalizedUsername = NormalizeUsername(username);
            if (_document.Users.Any(user => string.Equals(user.Username, normalizedUsername, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"User '{normalizedUsername}' already exists.");
            }

            if (string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException("Password is required.");
            }

            var now = DateTimeOffset.UtcNow;
            var user = new MatmonUser
            {
                Username = normalizedUsername,
                PasswordHash = MatmonPasswordHasher.Hash(password),
                Role = role,
                IsEnabled = true,
                CreatedUtc = now,
                UpdatedUtc = now
            };

            _document.Users.Add(user);
            QueueSave(SavePriority.Configuration);
            return CloneUser(user);
        }
    }

    /// <summary>
    /// Find-or-create a user for a "Sign in with Matmon Cloud" identity. An existing local account with that
    /// e-mail is signed into (its role/password stay under local control) and flagged CloudLinked so the UI
    /// shows it's cloud-capable; a new one is created as a CloudLinked, password-less (SSO-only) account.
    /// Either way the last-login stamp is refreshed.
    /// </summary>
    public MatmonUser UpsertCloudUser(string email, MatmonUserRole role)
    {
        var normalized = (email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized) || !normalized.Contains('@'))
        {
            throw new InvalidOperationException("A valid e-mail is required.");
        }

        lock (_gate)
        {
            EnsureDefaultUsers();
            var existing = _document.Users.FirstOrDefault(user =>
                (!string.IsNullOrWhiteSpace(user.Email) && string.Equals(user.Email, normalized, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(user.Username, normalized, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                if (!existing.IsEnabled)
                {
                    throw new InvalidOperationException("This account is disabled.");
                }

                // Same identity (matched by e-mail): mark it cloud-capable + stamp the login. It keeps its
                // local password if it has one, so it can show as both "Local" and "Cloud".
                // The Full Access tunnel calls this for EVERY request it replays (pages, static files, the live polls),
                // so it only saves when something changed - a new link, a new role, or a login stamp older than a few
                // minutes. It used to rewrite the whole workspace.json on each of them while a console was open.
                var loginNow = DateTimeOffset.UtcNow;
                var changed = !existing.CloudLinked;
                existing.CloudLinked = true;
                if (existing.LastLoginUtc is not { } lastLogin || loginNow - lastLogin >= TimeSpan.FromMinutes(5))
                {
                    existing.LastLoginUtc = loginNow;
                    changed = true;
                }

                // Propagate the cloud-asserted role for SSO-ONLY accounts (cloud-linked, no local password): the
                // cloud is their authority, so a demotion there (e.g. Owner->Viewer) must take effect on the
                // instance. An account that also has a LOCAL password keeps its locally-managed role - the cloud
                // must not silently re-grant/revoke a role an instance admin set by hand.
                if (string.IsNullOrWhiteSpace(existing.PasswordHash) && existing.Role != role)
                {
                    existing.Role = role;
                    existing.UpdatedUtc = loginNow;
                    changed = true;
                }

                if (changed)
                {
                    QueueSave(SavePriority.Configuration);
                }

                return CloneUser(existing);
            }

            var now = DateTimeOffset.UtcNow;
            var user = new MatmonUser
            {
                Username = normalized,
                Email = normalized,
                PasswordHash = string.Empty, // SSO-only until an admin sets a local password
                Role = role,
                IsEnabled = true,
                CloudLinked = true,
                CreatedUtc = now,
                UpdatedUtc = now,
                LastLoginUtc = now
            };
            _document.Users.Add(user);
            QueueSave(SavePriority.Configuration);
            return CloneUser(user);
        }
    }

    /// <summary>
    /// Find-or-create the ONE shared user for remote access as the managing partner (<c>partner:&lt;id&gt;</c>) or as Matmon
    /// Support (<c>support</c>): every person who comes in that way is signed in as it, so the instance shows the partner and
    /// Matmon as having access - not their individual staff. It follows the cloud's name and role, has no e-mail and no password,
    /// and a cloud-linked, password-less user that an earlier access created for <paramref name="personEmail"/> (before shared
    /// users existed) is removed - it was the same access under a personal name. Disabled = that access is locked out here.
    /// </summary>
    public MatmonUser UpsertRemoteAccessUser(string key, string displayName, MatmonUserRole role, string? personEmail)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? (key == RemoteAccess.SupportKey ? RemoteAccess.SupportName : "Partner") : displayName.Trim();
        if (name.Length > 120)
        {
            name = name[..120];
        }

        lock (_gate)
        {
            EnsureDefaultUsers();
            var now = DateTimeOffset.UtcNow;
            var changed = false;

            var person = (personEmail ?? string.Empty).Trim();
            if (person.Length > 0)
            {
                var stale = _document.Users.FirstOrDefault(user => user.RemoteAccessKey is null && user.CloudLinked
                    && string.IsNullOrWhiteSpace(user.PasswordHash)
                    && string.Equals(user.Email, person, StringComparison.OrdinalIgnoreCase));
                if (stale is not null && (stale.Role != MatmonUserRole.Admin
                    || _document.Users.Count(candidate => candidate.IsEnabled && candidate.Role == MatmonUserRole.Admin) > 1))
                {
                    _document.Users.Remove(stale);
                    _document.PushDevices?.RemoveAll(device => device.UserId == stale.Id);
                    _document.AppDevices?.RemoveAll(device => device.UserId == stale.Id);
                    changed = true;
                }
            }

            var shared = _document.Users.FirstOrDefault(user => string.Equals(user.RemoteAccessKey, key, StringComparison.Ordinal));
            var username = UniqueRemoteAccessName(name, shared?.Id);
            if (shared is null)
            {
                shared = new MatmonUser
                {
                    Username = username,
                    Email = string.Empty,
                    PasswordHash = string.Empty,
                    Role = role,
                    IsEnabled = true,
                    CloudLinked = true,
                    RemoteAccessKey = key,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    LastLoginUtc = now
                };
                _document.Users.Add(shared);
                QueueSave(SavePriority.Configuration);
                return CloneUser(shared);
            }

            if (!shared.IsEnabled)
            {
                if (changed)
                {
                    QueueSave(SavePriority.Configuration);
                }
                throw new InvalidOperationException("This access is switched off on this instance.");
            }

            if (shared.Username != username || shared.Role != role)
            {
                shared.Username = username;
                shared.Role = role;
                shared.UpdatedUtc = now;
                changed = true;
            }

            // Called for every request the tunnel replays - only a login stamp older than a few minutes is worth a save.
            if (shared.LastLoginUtc is not { } last || now - last >= TimeSpan.FromMinutes(5))
            {
                shared.LastLoginUtc = now;
                changed = true;
            }

            if (changed)
            {
                QueueSave(SavePriority.Configuration);
            }
            return CloneUser(shared);
        }
    }

    // The shared user's name must not collide with a local account's login name ("FeuSys" could be a person's user name).
    private string UniqueRemoteAccessName(string name, Guid? self)
    {
        var candidate = name;
        for (var n = 2; _document.Users.Any(user => user.Id != self && string.Equals(user.Username, candidate, StringComparison.OrdinalIgnoreCase)); n++)
        {
            candidate = $"{name} ({n})";
        }
        return candidate;
    }

    public bool HasLocalPassword(Guid userId)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            return user is not null && !string.IsNullOrWhiteSpace(user.PasswordHash);
        }
    }

    public ChangePasswordResult ChangeOwnPassword(Guid userId, string? currentPassword, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8)
        {
            return ChangePasswordResult.TooShort;
        }

        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            if (user is null)
            {
                return ChangePasswordResult.NotFound;
            }

            if (user.RemoteAccessKey is not null)
            {
                return ChangePasswordResult.NotAllowed; // the shared partner / support user never gets a local password
            }

            // If a local password already exists, require the current one; SSO-only accounts (no hash)
            // may set a first password without one (they're already authenticated via SSO).
            if (!string.IsNullOrWhiteSpace(user.PasswordHash) &&
                !MatmonPasswordHasher.Verify(currentPassword ?? string.Empty, user.PasswordHash))
            {
                return ChangePasswordResult.WrongCurrent;
            }

            user.PasswordHash = MatmonPasswordHasher.Hash(newPassword);
            user.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return ChangePasswordResult.Success;
        }
    }

    // --- Two-factor (TOTP). The secret is stored DataProtection-encrypted; verification stays inside the store. ---

    public TotpEnrollmentInfo? BeginTotpEnrollment(Guid userId, string issuer)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            if (user is null) { return null; }
            var secret = MatmonTotp.GenerateSecret();
            user.TotpSecretProtected = _credentialProtector.Protect(secret);
            user.TwoFactorEnabled = false; // not active until confirmed
            user.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return new TotpEnrollmentInfo(secret, MatmonTotp.BuildOtpauthUri(issuer, TotpAccountName(user), secret));
        }
    }

    public TotpEnrollmentInfo? GetPendingTotpEnrollment(Guid userId, string issuer)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            var secret = UnprotectOrNull(user?.TotpSecretProtected);
            if (user is null || user.TwoFactorEnabled || secret is null) { return null; }
            return new TotpEnrollmentInfo(secret, MatmonTotp.BuildOtpauthUri(issuer, TotpAccountName(user), secret));
        }
    }

    public bool ConfirmTotp(Guid userId, string code)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            var secret = UnprotectOrNull(user?.TotpSecretProtected);
            if (user is null || secret is null || !MatmonTotp.Verify(secret, code)) { return false; }
            user.TwoFactorEnabled = true;
            user.TotpEnrolledUtc = DateTimeOffset.UtcNow;
            user.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool VerifyTotp(Guid userId, string code)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            if (user is null || !user.TwoFactorEnabled) { return false; }
            return MatmonTotp.Verify(UnprotectOrNull(user.TotpSecretProtected), code);
        }
    }

    /// <summary>Turn 2FA off + clear the secret. The CALLER authorizes first (a valid TOTP or e-mailed code).</summary>
    public bool DisableTotp(Guid userId)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            if (user is null || !user.TwoFactorEnabled) { return false; }
            user.TwoFactorEnabled = false;
            user.TotpSecretProtected = null;
            user.TotpEnrolledUtc = null;
            user.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>The e-mail to send a login/disable code to, or null (unknown user or no e-mail on file).</summary>
    public string? GetUserEmail(Guid userId)
    {
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            return string.IsNullOrWhiteSpace(user?.Email) ? null : user.Email;
        }
    }

    private static string TotpAccountName(MatmonUser user) =>
        string.IsNullOrWhiteSpace(user.Email) ? user.Username : user.Email;

    private string? UnprotectOrNull(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) { return null; }
        try { return _credentialProtector.Unprotect(cipher); }
        catch { return null; }
    }

    public bool UpdateUser(Guid userId, string username, MatmonUserRole role, bool isEnabled, string? password)
    {
        lock (_gate)
        {
            EnsureDefaultUsers();
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            if (user is null)
            {
                return false;
            }

            var normalizedUsername = NormalizeUsername(username);
            if (_document.Users.Any(candidate =>
                    candidate.Id != userId &&
                    string.Equals(candidate.Username, normalizedUsername, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"User '{normalizedUsername}' already exists.");
            }

            user.Username = normalizedUsername;
            user.Role = role;
            user.IsEnabled = isEnabled;
            user.UpdatedUtc = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(password) && user.RemoteAccessKey is null)
            {
                user.PasswordHash = MatmonPasswordHasher.Hash(password);
            }

            if (!_document.Users.Any(candidate => candidate.IsEnabled && candidate.Role == MatmonUserRole.Admin))
            {
                user.Role = MatmonUserRole.Admin;
                user.IsEnabled = true;
            }

            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool DeleteUser(Guid userId)
    {
        lock (_gate)
        {
            EnsureDefaultUsers();
            var user = _document.Users.FirstOrDefault(candidate => candidate.Id == userId);
            if (user is null)
            {
                return false;
            }

            if (user.Role == MatmonUserRole.Admin &&
                _document.Users.Count(candidate => candidate.IsEnabled && candidate.Role == MatmonUserRole.Admin) <= 1)
            {
                throw new InvalidOperationException("At least one enabled admin user is required.");
            }

            _document.Users.Remove(user);
            _document.PushDevices?.RemoveAll(device => device.UserId == userId); // their devices go with them
            _document.AppDevices?.RemoveAll(device => device.UserId == userId); // and their signed-in apps
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public IReadOnlyList<MonitoringMap> GetMaps()
    {
        lock (_gate)
        {
            EnsureDefaultMaps();
            return _document.Maps
                .OrderBy(map => map.Name, StringComparer.OrdinalIgnoreCase)
                .Select(CloneMap)
                .ToArray();
        }
    }

    public MonitoringMap? FindMap(Guid id)
    {
        lock (_gate)
        {
            EnsureDefaultMaps();
            var map = _document.Maps.FirstOrDefault(candidate => candidate.Id == id);
            return map is null ? null : CloneMap(map);
        }
    }

    public MonitoringMap? FindMapByPublicToken(string publicToken)
    {
        if (string.IsNullOrWhiteSpace(publicToken))
        {
            return null;
        }

        lock (_gate)
        {
            EnsureDefaultMaps();
            var normalizedToken = publicToken.Trim();
            var map = _document.Maps.FirstOrDefault(candidate =>
                candidate.PublicEnabled &&
                string.Equals(candidate.PublicToken, normalizedToken, StringComparison.OrdinalIgnoreCase));
            return map is null ? null : CloneMap(map);
        }
    }

    public MonitoringMap CreateMap(MonitoringMap draft)
    {
        lock (_gate)
        {
            EnsureDefaultMaps();
            var now = DateTimeOffset.UtcNow;
            var map = new MonitoringMap
            {
                PublicToken = CreateToken(),
                CreatedUtc = now
            };
            ApplyMapDraft(map, draft);
            map.UpdatedUtc = now;

            _document.Maps.Add(map);
            QueueSave(SavePriority.Configuration);
            return CloneMap(map);
        }
    }

    public bool UpdateMap(Guid mapId, MonitoringMap draft)
    {
        lock (_gate)
        {
            EnsureDefaultMaps();
            var map = _document.Maps.FirstOrDefault(candidate => candidate.Id == mapId);
            if (map is null)
            {
                return false;
            }

            ApplyMapDraft(map, draft);
            map.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>Normalizes a draft's editable fields onto <paramref name="target"/> (a live document map for
    /// UpdateMap, or a freshly-constructed one for CreateMap). Columns/Rows/TilePadding/OuterMargin ARE
    /// authoritative geometry again under v2 (unlike the old free-px editor, which deliberately left them
    /// alone) - the caller round-trips the map's current values on the draft so editing a map never silently
    /// resets its grid.</summary>
    private static void ApplyMapDraft(MonitoringMap target, MonitoringMap draft)
    {
        target.Name = NormalizeMapName(draft.Name);
        target.Description = string.IsNullOrWhiteSpace(draft.Description) ? null : draft.Description.Trim();
        target.AspectRatioWidth = Math.Clamp(draft.AspectRatioWidth, 0, 64);
        target.AspectRatioHeight = Math.Clamp(draft.AspectRatioHeight, 0, 64);
        target.WallboardFit = draft.WallboardFit;
        target.DisplayTimeZoneId = string.IsNullOrWhiteSpace(draft.DisplayTimeZoneId) ? null : draft.DisplayTimeZoneId.Trim();
        target.AutoRotateSeconds = NormalizeAutoRotateSeconds(draft.AutoRotateSeconds);
        target.AutoRotateEnabled = draft.AutoRotateEnabled;
        target.PaginationMode = draft.PaginationMode;
        target.PublicEnabled = draft.PublicEnabled;
        target.ShowSlideHeaders = draft.ShowSlideHeaders;
        target.AlertSound = draft.AlertSound;
        target.Columns = Math.Clamp(draft.Columns, 4, 24);
        target.Rows = Math.Clamp(draft.Rows, 2, 16);
        target.TilePadding = Math.Clamp(draft.TilePadding, 0, 64);
        target.OuterMargin = Math.Clamp(draft.OuterMargin, 0, 96);

        var aspect = target.EffectiveAspect();
        var (logicalWidth, logicalHeight) = MonitoringMap.LogicalSizeFor(aspect.Width, aspect.Height);
        target.LogicalWidth = logicalWidth;
        target.LogicalHeight = logicalHeight;
        target.LayoutVersion = MonitoringMap.CurrentLayoutVersion;

        var normalizedSlides = NormalizeMapSlides(draft.Slides, target.Columns, target.Rows);
        target.Slides = normalizedSlides;
        target.Tiles = normalizedSlides[0].Tiles.Select(CloneMapTile).ToList();
    }

    private static int NormalizeAutoRotateSeconds(int seconds) => Math.Clamp(seconds, 3, 600);

    private static int? NormalizeSlideDurationSeconds(int? seconds) => seconds is int value ? Math.Clamp(value, 3, 600) : null;

    private static List<MonitoringMapSlide> NormalizeMapSlides(
        IReadOnlyList<MonitoringMapSlide> slides,
        int columns,
        int rows)
    {
        var result = (slides ?? [])
            .Select((slide, index) => new MonitoringMapSlide
            {
                Id = slide.Id == Guid.Empty ? Guid.NewGuid() : slide.Id,
                Name = string.IsNullOrWhiteSpace(slide.Name) ? $"Slide {index + 1}" : slide.Name.Trim(),
                Title = string.IsNullOrWhiteSpace(slide.Title) ? null : slide.Title.Trim(),
                Subtitle = string.IsNullOrWhiteSpace(slide.Subtitle) ? null : slide.Subtitle.Trim(),
                DurationSeconds = NormalizeSlideDurationSeconds(slide.DurationSeconds),
                BackgroundColor = NormalizeColor(slide.BackgroundColor),
                ShowHeader = slide.ShowHeader,
                // v4: every tile is put at a legal cell (an unplaced one gets the first free spot) and the
                // reading order is recomputed from the positions, so the stacked view and the DOM agree.
                Tiles = MonitoringMapPlacement.Normalize(NormalizeMapTiles(slide.Tiles ?? [], columns, rows), columns).ToList()
            })
            .ToList();

        if (result.Count == 0)
        {
            result.Add(new MonitoringMapSlide { Name = "Slide 1" });
        }

        return result;
    }

    public string RotateMapPublicToken(Guid mapId)
    {
        lock (_gate)
        {
            EnsureDefaultMaps();
            var map = _document.Maps.FirstOrDefault(candidate => candidate.Id == mapId);
            if (map is null)
            {
                return string.Empty;
            }

            map.PublicToken = CreateToken();
            map.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return map.PublicToken;
        }
    }

    public bool DeleteMap(Guid mapId)
    {
        lock (_gate)
        {
            EnsureDefaultMaps();
            var map = _document.Maps.FirstOrDefault(candidate => candidate.Id == mapId);
            if (map is null)
            {
                return false;
            }

            _document.Maps.Remove(map);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>The probe or agent host that reports under <paramref name="probeId"/> - what a probe endpoint serves. Live reference.</summary>
    public MonitoringContainerElement? FindRunnerByProbeId(string probeId)
    {
        if (string.IsNullOrWhiteSpace(probeId))
        {
            return null;
        }

        lock (_gate)
        {
            return (MonitoringContainerElement?)FindAgentHostLocked(probeId) ?? FindProbeByProbeId(probeId);
        }
    }

    private HostElement? FindAgentHostLocked(string probeId) =>
        EnumerateElements(_document.RootProbe)
            .OfType<HostElement>()
            .FirstOrDefault(host => host.Agent is { } agent && string.Equals(agent.ProbeId, probeId, StringComparison.OrdinalIgnoreCase));

    public ProbeElement? FindProbeByProbeId(string probeId)
    {
        if (string.IsNullOrWhiteSpace(probeId))
        {
            return null;
        }

        lock (_gate)
        {
            return EnumerateElements(_document.RootProbe)
                .OfType<ProbeElement>()
                .FirstOrDefault(probe => string.Equals(probe.ProbeId, probeId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<string> GetPrimaryProbeSubnets()
    {
        lock (_gate)
        {
            return (_document.RootProbe.Subnets ??= []).ToArray();
        }
    }

    public void AddPrimaryProbeSubnet(string cidr)
    {
        var normalized = (cidr ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        lock (_gate)
        {
            _document.RootProbe.Subnets ??= [];
            if (!_document.RootProbe.Subnets.Any(existing => string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                _document.RootProbe.Subnets.Add(normalized);
                QueueSave(SavePriority.Configuration);
            }
        }
    }

    public void RemovePrimaryProbeSubnet(string cidr)
    {
        var normalized = (cidr ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        lock (_gate)
        {
            _document.RootProbe.Subnets ??= [];
            if (_document.RootProbe.Subnets.RemoveAll(existing => string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                QueueSave(SavePriority.Configuration);
            }
        }
    }

    public MonitoringElement? FindElement(Guid id)
    {
        lock (_gate)
        {
            return EnumerateElements(_document.RootProbe)
                .FirstOrDefault(element => element.Id == id);
        }
    }

    public MonitoringTemplate? FindTemplate(Guid id)
    {
        lock (_gate)
        {
            return _document.Templates.FirstOrDefault(template => template.Id == id);
        }
    }

    /// <summary>
    /// Runs <paramref name="mutate"/> against the live element under <c>_gate</c>, then queues a save.
    /// This is the race-free way to edit an element: unlike <see cref="FindElement"/> + mutate + Save
    /// (which mutates outside the lock), the mutation here is serialized against readers and the
    /// polling service. Returns false if the id is unknown.
    /// </summary>
    public bool UpdateElement(Guid id, Action<MonitoringElement> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (_gate)
        {
            var element = FindElementInternal(id);
            if (element is null)
            {
                return false;
            }

            mutate(element);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>Template counterpart of <see cref="UpdateElement"/>: mutation runs under <c>_gate</c>.</summary>
    public bool UpdateTemplate(Guid id, Action<MonitoringTemplate> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (_gate)
        {
            var template = _document.Templates.FirstOrDefault(candidate => candidate.Id == id);
            if (template is null)
            {
                return false;
            }

            mutate(template);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>
    /// Resolves everything needed to execute a sensor - lineage, effective settings and target -
    /// atomically under <c>_gate</c>, returning a detached snapshot. Lets the polling hot path avoid
    /// walking the live element tree (which would race concurrent edits). Null if the id is not a sensor.
    /// </summary>
    public SensorExecutionPlan? GetSensorExecutionPlan(Guid sensorId)
    {
        lock (_gate)
        {
            if (FindElementInternal(sensorId) is not SensorElement sensor)
            {
                return null;
            }

            var lineage = BuildLineage(sensor);
            var templates = _document.Templates.ToDictionary(template => template.Id);
            // Resolve() builds a fresh MonitoringSettings (deep ApplyFrom), so it is already detached
            // from the live element settings.
            var effective = _telemetryInheritanceResolver.Resolve(lineage, templates);
            var target = SensorTargetResolver.Resolve(sensor, lineage);
            return new SensorExecutionPlan(sensor.Id, sensor.SensorTypeKey, target, sensor.IsPaused, effective);
        }
    }

    /// <summary>
    /// Walks an element's lineage to its owning probe under <c>_gate</c> and returns that probe's id when it
    /// is a REMOTE probe (has a parent). Null for the local primary root or an unknown element. Lets the
    /// create/test paths route an on-demand run for a not-yet-saved sensor by its selected parent. A sensor type that
    /// only the primary can run (<see cref="SensorPlacement"/>) never has a remote owner.
    /// </summary>
    public string? ResolveOwningRemoteProbeId(Guid elementId, string? sensorTypeKey = null)
    {
        if (SensorPlacement.RunsOnPrimaryOnly(sensorTypeKey))
        {
            return null;
        }

        lock (_gate)
        {
            if (FindElementInternal(elementId) is not { } element)
            {
                return null;
            }

            var runner = MonitoringTopology.FindRunner(BuildLineage(element));
            return MonitoringTopology.IsRemoteRunner(runner) ? MonitoringTopology.RunnerId(runner!) : null;
        }
    }

    /// <summary>The sensor-definition catalog. Entries are an immutable catalog (rebuilt on load, not
    /// mutated at runtime), so this is a lightweight accessor that avoids cloning the whole workspace.</summary>
    public IReadOnlyList<SensorDefinition> GetSensorDefinitions()
    {
        lock (_gate)
        {
            return _document.SensorDefinitions.ToArray();
        }
    }

    public NotificationSender? FindNotificationSender(Guid id)
    {
        lock (_gate)
        {
            return _document.NotificationSenders.FirstOrDefault(sender => sender.Id == id);
        }
    }

    public NotificationReceiver? FindNotificationReceiver(Guid id)
    {
        lock (_gate)
        {
            return _document.NotificationReceivers.FirstOrDefault(receiver => receiver.Id == id);
        }
    }

    public NotificationRule? FindNotificationRule(Guid id)
    {
        lock (_gate)
        {
            return _document.NotificationRules.FirstOrDefault(rule => rule.Id == id);
        }
    }

    public int CountPausedSensors()
    {
        lock (_gate)
        {
            return EnumerateElements(_document.RootProbe).OfType<SensorElement>().Count(sensor => sensor.IsPaused);
        }
    }

    public (int Open, int Acknowledged, int Error, int Warning) GetActiveAlertCounts()
    {
        lock (_gate)
        {
            var open = 0;
            var acknowledged = 0;
            var error = 0;
            var warning = 0;
            foreach (var alert in _document.Alerts)
            {
                if (!alert.IsActive)
                {
                    continue;
                }

                if (alert.IsAcknowledged)
                {
                    // An acknowledged alert is "handled" - it counts as Ack, never as an
                    // Error/Warning in the status, even if its underlying state is critical.
                    acknowledged++;
                    continue;
                }

                open++;

                // Severity split over the UNACKNOWLEDGED alerts (mirrors the Alerts page StateKey
                // mapping: Warning -> warning, Paused -> its own bucket, everything else -> error).
                if (alert.State == SensorState.Warning)
                {
                    warning++;
                }
                else if (alert.State != SensorState.Paused)
                {
                    error++;
                }
            }

            return (open, acknowledged, error, warning);
        }
    }

    public bool AcknowledgeAlert(Guid alertId, string? acknowledgedBy = null, string? note = null)
    {
        lock (_gate)
        {
            var alert = _document.Alerts.FirstOrDefault(candidate => candidate.Id == alertId);
            if (alert is null || !alert.IsActive)
            {
                return false;
            }

            var changed = false;
            if (!alert.IsAcknowledged)
            {
                alert.AcknowledgedUtc = DateTimeOffset.UtcNow;
                changed = true;
            }

            if (alert.AcknowledgedState != alert.State)
            {
                alert.AcknowledgedState = alert.State;
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(acknowledgedBy) &&
                !string.Equals(alert.AcknowledgedBy, acknowledgedBy.Trim(), StringComparison.Ordinal))
            {
                alert.AcknowledgedBy = acknowledgedBy.Trim();
                changed = true;
            }

            if (changed)
            {
                AddEvent(new MonitoringEvent
                {
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Kind = MonitoringEventKind.AlertAcknowledged,
                    ElementId = alert.ElementId,
                    ElementKind = alert.ElementKind,
                    ElementName = alert.ElementName,
                    ElementPath = alert.ElementPath,
                    State = alert.State,
                    Message = $"Alert acknowledged{(string.IsNullOrWhiteSpace(alert.AcknowledgedBy) ? string.Empty : $" by {alert.AcknowledgedBy}")}"
                        + (string.IsNullOrWhiteSpace(note) ? string.Empty : $": {note.Trim()[..Math.Min(note.Trim().Length, 500)]}"),
                    Actor = alert.AcknowledgedBy
                });
                QueueSave(SavePriority.Configuration);
            }

            // If the condition already recovered, acknowledging it now finishes the
            // job and closes the alert (Alerta-style "work it off").
            if (alert.RecoveredUtc is not null && alert.ResolvedUtc is null)
            {
                alert.ResolvedUtc = DateTimeOffset.UtcNow;
                AddEvent(new MonitoringEvent
                {
                    TimestampUtc = alert.ResolvedUtc.Value,
                    Kind = MonitoringEventKind.AlertResolved,
                    ElementId = alert.ElementId,
                    ElementKind = alert.ElementKind,
                    ElementName = alert.ElementName,
                    ElementPath = alert.ElementPath,
                    State = alert.State,
                    Message = alert.Message
                });
                QueueSave(SavePriority.Configuration);
            }

            return true;
        }
    }

    /// <summary>Mute = acknowledge + suppress: resolve the element's currently-active alert(s) to history now,
    /// and record a mute so future problem observations don't raise/re-open an alert (nor fire notifications)
    /// until it lifts. <paramref name="duration"/> null = permanent (until a manual un-mute).</summary>
    public void MuteElementAlerts(Guid elementId, TimeSpan? duration, string? mutedBy)
    {
        lock (_gate)
        {
            _document.AlertMutes ??= [];
            var now = DateTimeOffset.UtcNow;
            var until = duration.HasValue ? now + duration.Value : (DateTimeOffset?)null;
            var by = string.IsNullOrWhiteSpace(mutedBy) ? null : mutedBy.Trim();

            var existing = _document.AlertMutes.FirstOrDefault(mute => mute.ElementId == elementId);
            if (existing is null)
            {
                existing = new AlertMute { ElementId = elementId };
                _document.AlertMutes.Add(existing);
            }

            existing.MutedAtUtc = now;
            existing.MutedUntilUtc = until;
            existing.MutedBy = by;

            var scope = until is null ? "permanently" : $"until {until.Value.ToDisplay():g}";
            var elementName = FindElementInternal(elementId)?.Name ?? string.Empty;

            // Clear the current episode to history so it leaves the active list (the mute keeps it from coming back).
            ResolveAlertsForElement(elementId, now, $"Muted {scope}{(by is null ? string.Empty : $" by {by}")}");

            AddEvent(new MonitoringEvent
            {
                TimestampUtc = now,
                Kind = MonitoringEventKind.AlertMuted,
                ElementId = elementId,
                ElementName = elementName,
                Message = $"Alerts muted {scope}{(by is null ? string.Empty : $" by {by}")}",
                Actor = by
            });
            QueueSave(SavePriority.Configuration);
        }
    }

    public bool UnmuteElement(Guid elementId, string? by)
    {
        lock (_gate)
        {
            _document.AlertMutes ??= [];
            if (_document.AlertMutes.RemoveAll(mute => mute.ElementId == elementId) == 0)
            {
                return false;
            }

            var trimmedBy = string.IsNullOrWhiteSpace(by) ? null : by.Trim();
            AddEvent(new MonitoringEvent
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = MonitoringEventKind.AlertUnmuted,
                ElementId = elementId,
                ElementName = FindElementInternal(elementId)?.Name ?? string.Empty,
                Message = $"Alerts un-muted{(trimmedBy is null ? string.Empty : $" by {trimmedBy}")}",
                Actor = trimmedBy
            });
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>The currently-muted elements (expired mutes are pruned), each with its resolved name/path for the UI.</summary>
    public IReadOnlyList<AlertMuteInfo> GetActiveAlertMutes()
    {
        lock (_gate)
        {
            _document.AlertMutes ??= [];
            var now = DateTimeOffset.UtcNow;
            if (_document.AlertMutes.RemoveAll(mute => !mute.IsActiveAt(now)) > 0)
            {
                QueueSave(SavePriority.Configuration);
            }

            return _document.AlertMutes
                .Select(mute =>
                {
                    var element = FindElementInternal(mute.ElementId);
                    return new AlertMuteInfo(
                        mute.ElementId,
                        element?.Name ?? "(deleted element)",
                        element is null ? string.Empty : GetElementPath(element),
                        mute.MutedUntilUtc,
                        mute.IsPermanent,
                        mute.MutedBy);
                })
                .OrderBy(mute => mute.ElementName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>Under <c>_gate</c>: is this element's alerting currently muted? Prunes an expired mute in passing.</summary>
    private bool IsElementMutedLocked(Guid elementId, DateTimeOffset now)
    {
        if (_document.AlertMutes is not { Count: > 0 })
        {
            return false;
        }

        var mute = _document.AlertMutes.FirstOrDefault(candidate => candidate.ElementId == elementId);
        if (mute is null)
        {
            return false;
        }

        if (mute.IsActiveAt(now))
        {
            return true;
        }

        _document.AlertMutes.Remove(mute);
        return false;
    }

    private static bool ShouldCleanupHistory(StorageCleanupScope scope)
    {
        return scope is StorageCleanupScope.Telemetry
            or StorageCleanupScope.SensorHistory
            or StorageCleanupScope.Everything;
    }

    private static bool ShouldCleanupEvents(StorageCleanupScope scope)
    {
        return scope is StorageCleanupScope.Events
            or StorageCleanupScope.Everything;
    }

    private static bool ShouldCleanupStatistics(StorageCleanupScope scope)
    {
        return scope is StorageCleanupScope.Telemetry
            or StorageCleanupScope.Statistics
            or StorageCleanupScope.Everything;
    }


    public ProbeElement CreateProbe(Guid? parentId, string name, string? description)
    {
        lock (_gate)
        {
            var parent = ResolveParentContainer(parentId, MonitoringElementKind.Probe);
            var probe = new ProbeElement(string.IsNullOrWhiteSpace(name) ? "Probe" : name.Trim())
            {
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                ProbeId = GenerateUniqueProbeId(name),
                EnrollmentToken = CreateToken()
            };

            AddChild(parent, probe);
            EnsureProbeHeartbeatSensor(probe);
            QueueSave(SavePriority.Configuration);
            return probe;
        }
    }

    public FolderElement CreateFolder(Guid parentId, string name, string? description)
    {
        lock (_gate)
        {
            var parent = ResolveParentContainer(parentId, MonitoringElementKind.Probe, MonitoringElementKind.Folder);
            var folder = new FolderElement(string.IsNullOrWhiteSpace(name) ? "Folder" : name.Trim())
            {
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
            };

            AddChild(parent, folder);
            QueueSave(SavePriority.Configuration);
            return folder;
        }
    }

    public HostElement CreateHost(Guid parentId, string name, string address, string? description)
    {
        lock (_gate)
        {
            var parent = ResolveParentContainer(parentId, MonitoringElementKind.Probe, MonitoringElementKind.Folder);
            var host = new HostElement(string.IsNullOrWhiteSpace(name) ? "Host" : name.Trim())
            {
                Address = address?.Trim() ?? string.Empty,
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
            };

            AddChild(parent, host);
            QueueSave(SavePriority.Configuration);
            return host;
        }
    }

    public SensorElement CreateSensor(
        Guid parentId,
        string name,
        string sensorTypeKey,
        string target,
        string? description,
        MonitoringSettings? settings = null)
    {
        lock (_gate)
        {
            if (string.Equals(sensorTypeKey, ProbeHeartbeatSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(target))
            {
                throw new InvalidOperationException("Heartbeat sensors must be attached to a non-root probe.");
            }

            var parent = ResolveParentContainer(parentId, MonitoringElementKind.Probe, MonitoringElementKind.Folder, MonitoringElementKind.Host);
            if (!_document.SensorDefinitions.Any(definition => string.Equals(definition.Key, sensorTypeKey, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Unknown sensor type '{sensorTypeKey}'.");
            }

            var sensor = new SensorElement(
                string.IsNullOrWhiteSpace(name) ? "Sensor" : name.Trim(),
                sensorTypeKey.Trim(),
                target?.Trim() ?? string.Empty)
            {
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
            };

            if (settings is not null)
            {
                sensor.Settings.ApplyFrom(settings);
            }

            // Seed sensible default conditions for this sensor type onto its own settings (only
            // where the user hasn't set one), so a new sensor alarms sensibly out of the box.
            SensorThresholdDefaults.Apply(sensorTypeKey, sensor.Settings);

            // A push sensor is reached by its token - it gets one at birth.
            PushSensor.EnsureToken(sensorTypeKey, sensor.Settings);

            // SSL expiry warning/critical lives on the remainingDays channel thresholds; its own
            // seeder also migrates the legacy ssl.warningDays/criticalDays params.
            if (string.Equals(sensorTypeKey, SslCertificateSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase))
            {
                SslCertificateSensorExecutor.EnsureDefaultThresholds(sensor.Settings);
            }

            AddChild(parent, sensor);
            QueueSave(SavePriority.Configuration);
            return sensor;
        }
    }

    /// <summary>Invariant: every push sensor has a token (one restored or hand-edited without one would be unreachable).</summary>
    private void EnsurePushTokens()
    {
        foreach (var sensor in EnumerateElements(_document.RootProbe).OfType<SensorElement>())
        {
            PushSensor.EnsureToken(sensor.SensorTypeKey, sensor.Settings);
        }
    }

    public PushSensorTarget? FindPushSensor(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128)
        {
            return null;
        }

        var wanted = System.Text.Encoding.UTF8.GetBytes(token.Trim());
        lock (_gate)
        {
            foreach (var sensor in EnumerateElements(_document.RootProbe).OfType<SensorElement>())
            {
                if (string.Equals(sensor.SensorTypeKey, PushSensor.Key, StringComparison.OrdinalIgnoreCase)
                    && sensor.Settings.Parameters.TryGetValue(PushSensor.TokenParameter, out var stored)
                    && !string.IsNullOrWhiteSpace(stored)
                    && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(wanted, System.Text.Encoding.UTF8.GetBytes(stored.Trim())))
                {
                    return new PushSensorTarget(sensor.Id, sensor.Name, sensor.IsPaused);
                }
            }

            return null;
        }
    }

    public MonitoringTemplate CreateTemplate(string name, MonitoringTemplateScope targetKind, Guid? parentTemplateId)
    {
        lock (_gate)
        {
            if (parentTemplateId is Guid parentId && _document.Templates.All(template => template.Id != parentId))
            {
                throw new InvalidOperationException($"Template parent '{parentId}' does not exist.");
            }

            var template = new MonitoringTemplate
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Template" : name.Trim(),
                TargetKind = targetKind,
                ParentTemplateId = parentTemplateId
            };

            _document.Templates.Add(template);
            QueueSave(SavePriority.Configuration);
            return template;
        }
    }

    public NotificationSender CreateNotificationSender(string name)
    {
        lock (_gate)
        {
            var sender = new NotificationSender
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Notification sender" : name.Trim()
            };

            _document.NotificationSenders.Add(sender);
            QueueSave(SavePriority.Configuration);
            return sender;
        }
    }

    public NotificationReceiver CreateNotificationReceiver(string name)
    {
        lock (_gate)
        {
            var receiver = new NotificationReceiver
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Notification receiver" : name.Trim()
            };

            _document.NotificationReceivers.Add(receiver);
            QueueSave(SavePriority.Configuration);
            return receiver;
        }
    }

    public NotificationRule CreateNotificationRule(string name)
    {
        lock (_gate)
        {
            var rule = new NotificationRule
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Notification rule" : name.Trim()
            };

            rule.TriggerStates.Add(SensorState.Warning);
            rule.TriggerStates.Add(SensorState.Critical);

            _document.NotificationRules.Add(rule);
            QueueSave(SavePriority.Configuration);
            return rule;
        }
    }

    public bool HasEmailNotifications()
    {
        lock (_gate)
        {
            return _document.NotificationSenders.Any(sender => sender.Kind == NotificationEndpointKind.Email);
        }
    }

    public WorkspaceBackupSettings GetBackupSettings()
    {
        lock (_gate)
        {
            var settings = _document.BackupSettings ??= new();
            return new WorkspaceBackupSettings
            {
                ProtectedPassphrase = settings.HasPassphrase ? "set" : null,
                PassphraseHydrationFailed = settings.HasPassphrase,
                BeforeUpdate = settings.BeforeUpdate,
                DefaultLocalJobCreated = settings.DefaultLocalJobCreated,
                DefaultCloudJobCreated = settings.DefaultCloudJobCreated
            };
        }
    }

    public string? GetBackupPassphrase()
    {
        lock (_gate)
        {
            return string.IsNullOrEmpty(_document.BackupSettings?.Passphrase) ? null : _document.BackupSettings.Passphrase;
        }
    }

    public void SetBackupPassphrase(string? passphrase)
    {
        var value = string.IsNullOrEmpty(passphrase) ? null : passphrase;
        if (value is not null && value.Length < MinPortablePassphraseLength)
        {
            throw new ArgumentException($"The backup passphrase must be at least {MinPortablePassphraseLength} characters.", nameof(passphrase));
        }

        lock (_gate)
        {
            var settings = _document.BackupSettings ??= new();
            settings.Passphrase = value;
            settings.ProtectedPassphrase = null;
            settings.PassphraseHydrationFailed = false;
            QueueSave(SavePriority.Configuration);
        }
    }

    public void SetPreUpdateBackup(PreUpdateBackupMode mode)
    {
        lock (_gate)
        {
            (_document.BackupSettings ??= new()).BeforeUpdate = Enum.IsDefined(mode) ? mode : PreUpdateBackupMode.Local;
            QueueSave(SavePriority.Configuration);
        }
    }

    public Matmon.Host.Services.SelfUpdate.SelfUpdateSettings GetSelfUpdateSettings()
    {
        lock (_gate)
        {
            return (_document.SelfUpdate ?? new()).Normalized();
        }
    }

    public void UpdateSelfUpdateSettings(Matmon.Host.Services.SelfUpdate.SelfUpdateSettings settings)
    {
        lock (_gate)
        {
            _document.SelfUpdate = settings.Normalized();
            QueueSave(SavePriority.Configuration);
        }
    }

    public bool IsMcpEnabled()
    {
        lock (_gate)
        {
            return _document.McpEnabled;
        }
    }

    public void SetMcpEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_document.McpEnabled != enabled)
            {
                _document.McpEnabled = enabled;
                QueueSave(SavePriority.Configuration);
            }
        }
    }

    public (string? Configured, string? Remembered) GetPublicAddress()
    {
        lock (_gate)
        {
            return (_document.PublicBaseUrl, _document.LastDirectOrigin);
        }
    }

    public string? SetPublicBaseUrl(string? url)
    {
        var trimmed = url?.Trim();
        string? normalized = null;
        if (!string.IsNullOrEmpty(trimmed))
        {
            normalized = BrandingSafety.SafeContactUrl(trimmed)?.TrimEnd('/');
            if (normalized is null || new Uri(normalized).PathAndQuery.Length > 1 && !string.IsNullOrEmpty(new Uri(normalized).Query))
            {
                return "Enter the full address, starting with https:// or http:// (for example https://monitor.example.com).";
            }
        }

        lock (_gate)
        {
            _document.PublicBaseUrl = normalized;
            QueueSave(SavePriority.Configuration);
        }

        return null;
    }

    public void RememberDirectOrigin(string origin)
    {
        if (BrandingSafety.SafeContactUrl(origin) is not { } safe)
        {
            return;
        }

        safe = safe.TrimEnd('/');
        lock (_gate)
        {
            if (string.Equals(_document.LastDirectOrigin, safe, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // A visit on localhost says nothing about where others reach the instance - it never replaces a real address.
            if (_document.LastDirectOrigin is not null && IsLoopbackOrigin(safe) && !IsLoopbackOrigin(_document.LastDirectOrigin))
            {
                return;
            }

            _document.LastDirectOrigin = safe;
            QueueSave(SavePriority.Configuration);
        }
    }

    private static bool IsLoopbackOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> GetAllowedProgramPaths()
    {
        lock (_gate)
        {
            return [.. _document.AllowedProgramPaths ??= []];
        }
    }

    public void SetAllowedProgramPaths(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            _document.AllowedProgramPaths = LocalProgramSensorExecutor.ParseAllowList(string.Join('\n', paths))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
            ApplyProgramAllowListLocked();
            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>Puts the stored allow-list into effect on this process and into the program choice the sensor editors show.</summary>
    private void ApplyProgramAllowListLocked()
    {
        LocalProgramSensorExecutor.SetConfiguredAllowList(_document.AllowedProgramPaths ?? []);
        var index = _document.SensorDefinitions.FindIndex(definition =>
            string.Equals(definition.Key, LocalProgramSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return;
        }

        var options = LocalProgramSensorExecutor.BuildBaseOptions();
        var definition = _document.SensorDefinitions[index];
        _document.SensorDefinitions[index] = definition with
        {
            Parameters = definition.Parameters
                .Select(parameter => parameter.Key == "program.base" ? parameter with { Options = options } : parameter)
                .ToList()
        };
    }

    public Matmon.Host.Services.SelfUpdate.SelfUpdateOutcome? GetSelfUpdateOutcome()
    {
        lock (_gate)
        {
            return _document.SelfUpdateOutcome;
        }
    }

    public void RecordSelfUpdateOutcome(Matmon.Host.Services.SelfUpdate.SelfUpdateOutcome outcome)
    {
        lock (_gate)
        {
            _document.SelfUpdateOutcome = outcome;
            QueueSave(SavePriority.Configuration);
        }
    }

    public Matmon.Core.Syslog.SyslogSettings GetSyslogSettings()
    {
        lock (_gate)
        {
            return (_document.Syslog ?? new()).Normalized();
        }
    }

    public void UpdateSyslogSettings(Matmon.Core.Syslog.SyslogSettings settings)
    {
        lock (_gate)
        {
            _document.Syslog = settings.Normalized();
            QueueSave(SavePriority.Configuration);
        }
    }

    public Matmon.Core.SnmpTraps.SnmpTrapSettings GetSnmpTrapSettings()
    {
        lock (_gate)
        {
            return (_document.SnmpTraps ?? new()).Normalized();
        }
    }

    public void UpdateSnmpTrapSettings(Matmon.Core.SnmpTraps.SnmpTrapSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            _document.SnmpTraps = settings.Normalized();
            QueueSave(SavePriority.Configuration);
        }
    }

    public IReadOnlyList<PluginAssignment> GetPluginAssignments()
    {
        lock (_gate)
        {
            return (_document.Plugins ??= []).Select(assignment => assignment.Clone()).ToList();
        }
    }

    public IReadOnlyList<PluginAssignment> GetPluginAssignmentsForProbe(string probeId)
    {
        lock (_gate)
        {
            var probe = EnumerateElements(_document.RootProbe).OfType<ProbeElement>()
                .FirstOrDefault(candidate => string.Equals(candidate.ProbeId, probeId, StringComparison.OrdinalIgnoreCase));
            return probe is null
                ? []
                : (_document.Plugins ??= []).Where(assignment => assignment.ProbeElementId == probe.Id).Select(assignment => assignment.Clone()).ToList();
        }
    }

    public PluginAssignment SavePluginAssignment(PluginAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        lock (_gate)
        {
            if (EnumerateElements(_document.RootProbe).OfType<ProbeElement>().All(probe => probe.Id != assignment.ProbeElementId))
            {
                throw new InvalidOperationException("That probe does not exist (any more).");
            }

            var plugins = _document.Plugins ??= [];
            var stored = assignment.Clone();
            stored.PluginId = stored.PluginId.Trim();
            var index = plugins.FindIndex(existing => existing.Id == stored.Id);
            if (index >= 0)
            {
                plugins[index] = stored;
            }
            else
            {
                plugins.Add(stored);
            }

            QueueSave(SavePriority.Configuration);
            return stored.Clone();
        }
    }

    public bool DeletePluginAssignment(Guid id)
    {
        lock (_gate)
        {
            var removed = (_document.Plugins ??= []).RemoveAll(assignment => assignment.Id == id) > 0;
            if (removed)
            {
                QueueSave(SavePriority.Configuration);
            }

            return removed;
        }
    }

    public SummaryReportSettings GetSummaryReportSettings()
    {
        lock (_gate)
        {
            return _document.SummaryReport.Clone();
        }
    }

    public void UpdateSummaryReportSettings(SummaryReportSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            // Preserve the runtime LastSentUtc bookkeeping; the caller only supplies the user-set fields.
            var lastSent = _document.SummaryReport.LastSentUtc;
            var updated = settings.Clone();
            updated.LastSentUtc = lastSent;
            _document.SummaryReport = updated;
            QueueSave(SavePriority.Configuration);
        }
    }

    public void MarkSummaryReportSent(DateTimeOffset sentUtc)
    {
        lock (_gate)
        {
            _document.SummaryReport.LastSentUtc = sentUtc;
            QueueSave(SavePriority.Configuration);
        }
    }

    public CloudConnectionState GetCloudConnection()
    {
        lock (_gate)
        {
            return _document.Cloud.Clone();
        }
    }

    public void UpdateCloudConnection(CloudConnectionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            var previous = _document.Cloud;
            _document.Cloud = state.Clone(); // keep the live status/heartbeat in memory for the Config page
            // Only PERSIST when a durable field changed (the link identity). LastStatus/LastHeartbeatUtc change
            // every heartbeat (~30s) and are purely decorative after a restart (the next beat refreshes them), so
            // saving them each beat pointlessly re-serialised the whole workspace.json + re-protected every secret.
            var identityChanged =
                previous is null
                || previous.InstanceId != state.InstanceId
                || !string.Equals(previous.CloudUrl, state.CloudUrl, StringComparison.Ordinal);
            // The first good heartbeat of a link (wizard, System > Cloud, an environment link - all end here) sets up the
            // nightly cloud backup.
            if (string.Equals(state.LastStatus, "ok", StringComparison.Ordinal) && state.InstanceId is not null
                && EnsureDefaultBackupJobsLocked(cloudConnected: true))
            {
                identityChanged = true;
            }
            if (identityChanged)
            {
                QueueSave(SavePriority.Configuration);
            }
        }
    }

    public CloudConnectionSettings GetCloudConnectionSettings()
    {
        lock (_gate)
        {
            return _document.CloudSettings.Clone();
        }
    }

    /// <summary>Unprotects the stored instance token (for the cloud connection service). Null if none/unreadable.</summary>
    public string? GetCloudConnectionToken()
    {
        lock (_gate)
        {
            var protectedToken = _document.CloudSettings.ProtectedToken;
            if (string.IsNullOrEmpty(protectedToken))
            {
                return null;
            }

            try
            {
                return _credentialProtector.Unprotect(protectedToken);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>Connect/save the cloud link from the UI. A null/blank token keeps the stored one.</summary>
    public void SetCloudConnectionSettings(string? url, string? instanceId, string? token, bool enabled)
    {
        lock (_gate)
        {
            var settings = _document.CloudSettings;
            var newInstanceId = string.IsNullOrWhiteSpace(instanceId) ? null : instanceId.Trim();
            if (!string.Equals(settings.InstanceId, newInstanceId, StringComparison.OrdinalIgnoreCase))
            {
                // Another cloud instance: the licence cached for the previous one is not this one's.
                _document.LicenseToken = null;
            }

            settings.Url = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
            settings.InstanceId = newInstanceId;
            if (!string.IsNullOrWhiteSpace(token))
            {
                settings.ProtectedToken = _credentialProtector.Protect(token.Trim());
            }
            settings.Enabled = enabled;
            settings.Configured = true;
            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>Disconnect from the UI: disable + drop the token, and mark configured so env no longer re-links.</summary>
    public void DisconnectCloud()
    {
        lock (_gate)
        {
            _document.CloudSettings.Enabled = false;
            _document.CloudSettings.ProtectedToken = null;
            _document.CloudSettings.Configured = true;
            // The licence came with the link and leaves with it. It used to stay: a disconnected (or unlinked and
            // reconnected) installation kept the old instance's paid plan until that token's lease ran out.
            _document.LicenseToken = null;
            // Turn off the cloud-dependent features so they can't silently fail once unlinked: relay rules would
            // otherwise keep selecting the "Matmon Cloud" sender and drop every alert (only a log warning), and
            // Full Access would keep trying to open a tunnel with no token. Re-enable them after reconnecting.
            _document.CloudSettings.RelayAlerts = false;
            _document.CloudSettings.FullAccessEnabled = false;
            var cloudSender = _document.NotificationSenders.FirstOrDefault(sender => sender.Kind == NotificationEndpointKind.Cloud);
            if (cloudSender is not null)
            {
                cloudSender.Enabled = false; // keep the sender so rules keep their reference for a later reconnect
            }
            _document.Cloud = new CloudConnectionState { LastStatus = "disconnected" };
            // Drop any cached managing-partner branding: once unlinked there is no cloud left to send
            // HasPartner=false, so without this the stale logo/name/colour would render in the UI + reports forever.
            _document.ServicePartner = null;
            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>Master switch for cloud alert relay. Enabling provisions/enables the built-in "Matmon Cloud"
    /// notification sender so rules can select it (recipients come from the rule's receiver); disabling
    /// turns that sender off but keeps it, so rules keep their reference for when relay is re-enabled.</summary>
    public void SetCloudRelaySettings(bool relayAlerts)
    {
        lock (_gate)
        {
            _document.CloudSettings.RelayAlerts = relayAlerts;

            var cloudSender = _document.NotificationSenders.FirstOrDefault(sender => sender.Kind == NotificationEndpointKind.Cloud);
            if (relayAlerts)
            {
                if (cloudSender is null)
                {
                    _document.NotificationSenders.Add(new NotificationSender
                    {
                        Name = "Matmon Cloud",
                        Kind = NotificationEndpointKind.Cloud,
                        Enabled = true
                    });
                }
                else
                {
                    cloudSender.Enabled = true;
                }
            }
            else if (cloudSender is not null)
            {
                cloudSender.Enabled = false;
            }

            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>Enable/disable Full Access (the outbound UI tunnel).</summary>
    public void SetCloudFullAccess(bool enabled)
    {
        lock (_gate)
        {
            _document.CloudSettings.FullAccessEnabled = enabled;
            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>Set the cloud heartbeat cadence (seconds); null clears the override. Floored at 15s.</summary>
    public void SetCloudHeartbeatInterval(int? seconds)
    {
        lock (_gate)
        {
            _document.CloudSettings.CloudHeartbeatIntervalSeconds = seconds is { } value ? Math.Max(15, value) : null;
            QueueSave(SavePriority.Configuration);
        }
    }

    public string? GetLicenseToken()
    {
        lock (_gate)
        {
            return _document.LicenseToken;
        }
    }

    /// <summary>Caches the cloud-issued license token (for offline validation). Only saves on change.</summary>
    // The cloud re-signs the license token every heartbeat (its iss/expiry are stamped with UtcNow), so the string
    // differs each beat even when the actual plan is unchanged. Keep the freshest token in memory always (offline
    // validation uses it), but only PERSIST it occasionally - otherwise every ~30s heartbeat rewrote the whole
    // workspace.json (re-protecting every secret). A persisted token up to this old is still valid (14-day lease),
    // so a restart validates fine until the next beat refreshes it.
    private DateTimeOffset? _lastLicenseTokenPersistUtc;
    private static readonly TimeSpan LicenseTokenPersistInterval = TimeSpan.FromHours(6);

    public void SetLicenseToken(string? token, bool persistImmediately = false)
    {
        lock (_gate)
        {
            if (string.Equals(_document.LicenseToken, token, StringComparison.Ordinal))
            {
                return;
            }

            var hadNone = string.IsNullOrEmpty(_document.LicenseToken);
            _document.LicenseToken = token; // always keep the live token fresh for offline validation
            var now = DateTimeOffset.UtcNow;
            // Persist on a real transition (first token / cleared), on an explicit manual set (offline token paste),
            // or at most once per interval - NOT every heartbeat (the cloud re-signs the token each beat).
            if (persistImmediately || hadNone || string.IsNullOrEmpty(token)
                || _lastLicenseTokenPersistUtc is null
                || now - _lastLicenseTokenPersistUtc.Value >= LicenseTokenPersistInterval)
            {
                _lastLicenseTokenPersistUtc = now;
                QueueSave(SavePriority.Configuration);
            }
        }
    }

    /// <summary>The managing service partner (name/contact + branding), cached from the cloud on heartbeat.</summary>
    public ServicePartnerInfo? GetServicePartnerInfo()
    {
        lock (_gate)
        {
            return _document.ServicePartner?.Clone();
        }
    }

    /// <summary>Just the partner brand accent colour (no logo clone) - the per-page layout reads this on every
    /// render to re-theme the app, so it must stay cheap (avoids cloning the potentially ~256KB logo bytes).</summary>
    public string? GetServicePartnerBrandColor()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false } partner ? partner.BrandColor : null;
        }
    }

    /// <summary>Just the managing partner's display name (no logo clone) - for the per-render sidebar "Managed by" line.
    /// Null when branding is suppressed (the relationship stays; only the visual brand is hidden).</summary>
    public string? GetServicePartnerName()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false } partner ? partner.Name : null;
        }
    }

    /// <summary>White-label product name (no logo clone) - when set, the partner's brand replaces "Matmon" in the
    /// sidebar/login/title. Null unless a partner set one and branding isn't suppressed.</summary>
    public string? GetServicePartnerProductName()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false } partner
                && !string.IsNullOrWhiteSpace(partner.ProductName)
                    ? partner.ProductName
                    : null;
        }
    }

    /// <summary>Whether a partner logo is available to render (no clone) - so the layout only emits the logo
    /// &lt;img&gt; when one actually exists, avoiding a broken-image icon when a product name is set without a logo.</summary>
    public bool GetServicePartnerHasLogo()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, LogoPng.Length: > 0 };
        }
    }

    /// <summary>Whether the partner logo is a complete OEM lockup (show it alone; don't stack the product name beneath).</summary>
    public bool GetServicePartnerLogoIsOem()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, LogoIsOem: true };
        }
    }

    /// <summary>White-label slogan (no logo clone), shown beneath the product name; null when suppressed/none.</summary>
    public string? GetServicePartnerSlogan()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false } partner
                && !string.IsNullOrWhiteSpace(partner.Slogan)
                    ? partner.Slogan
                    : null;
        }
    }

    /// <summary>The partner secondary accent colour (no logo clone), or null.</summary>
    public string? GetServicePartnerSecondaryColor()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false } partner ? partner.BrandColorSecondary : null;
        }
    }

    /// <summary>The partner sidebar layout (0 = logo top / name below, 1 = logo left / name right); 0 when none.</summary>
    public int GetServicePartnerSidebarStyle()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false } partner ? partner.SidebarStyle : 0;
        }
    }

    /// <summary>Whether a partner small logo (favicon) is available to render (no clone).</summary>
    public bool GetServicePartnerHasSmallLogo()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, SmallLogoPng.Length: > 0 };
        }
    }

    /// <summary>The partner small-logo bytes + MIME (cloned once) for the favicon endpoint; null when suppressed / none.</summary>
    public (byte[] Bytes, string ContentType)? GetServicePartnerSmallLogo()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, SmallLogoPng: { Length: > 0 } small } partner
                ? ((byte[])small.Clone(), string.IsNullOrWhiteSpace(partner.SmallLogoContentType) ? "image/png" : partner.SmallLogoContentType)
                : null;
        }
    }

    /// <summary>The partner logo bytes + MIME (cloned once) for the branding-logo endpoint; null when suppressed
    /// or none. Served via a cached endpoint rather than inlined so the prominently-shown logo isn't re-sent per page.</summary>
    public (byte[] Bytes, string ContentType)? GetServicePartnerLogo()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, LogoPng: { Length: > 0 } logo } partner
                ? ((byte[])logo.Clone(), string.IsNullOrWhiteSpace(partner.LogoContentType) ? "image/png" : partner.LogoContentType)
                : null;
        }
    }

    /// <summary>Whether the partner has its own logo for dark mode (no clone) - the layouts then show one of two pictures by theme.</summary>
    public bool GetServicePartnerHasDarkLogo()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, LogoPng.Length: > 0, LogoDarkPng.Length: > 0 };
        }
    }

    /// <summary>The partner's dark-mode logo (cloned) for its endpoint; null when there is none or branding is suppressed.</summary>
    public (byte[] Bytes, string ContentType)? GetServicePartnerDarkLogo()
    {
        lock (_gate)
        {
            return _document.ServicePartner is { HasPartner: true, BrandingSuppressed: false, LogoPng.Length: > 0, LogoDarkPng: { Length: > 0 } logo } partner
                ? ((byte[])logo.Clone(), string.IsNullOrWhiteSpace(partner.LogoDarkContentType) ? "image/png" : partner.LogoDarkContentType)
                : null;
        }
    }

    /// <summary>Caches the cloud-reported service partner. Only saves on change.</summary>
    public void SetServicePartnerInfo(ServicePartnerInfo? info)
    {
        lock (_gate)
        {
            if (info is null)
            {
                if (_document.ServicePartner is null)
                {
                    return;
                }
                _document.ServicePartner = null;
            }
            else
            {
                if (info.ValueEquals(_document.ServicePartner))
                {
                    return;
                }
                _document.ServicePartner = info.Clone();
            }

            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>The admin-configured system display timezone (IANA id); null = server local.</summary>
    public string? GetDisplayTimeZoneId()
    {
        lock (_gate)
        {
            return _document.DisplayTimeZoneId;
        }
    }

    /// <summary>Set the system default display timezone (IANA id, or null to clear). Only saves on change.</summary>
    public void SetDisplayTimeZoneId(string? timeZoneId)
    {
        var normalized = string.IsNullOrWhiteSpace(timeZoneId) ? null : timeZoneId.Trim();
        lock (_gate)
        {
            if (string.Equals(_document.DisplayTimeZoneId, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _document.DisplayTimeZoneId = normalized;
            QueueSave(SavePriority.Configuration);
        }
    }

    /// <summary>Set a user's per-user display-timezone override (IANA id, or null to clear).</summary>
    public bool SetUserTimeZone(Guid userId, string? timeZoneId)
    {
        var normalized = string.IsNullOrWhiteSpace(timeZoneId) ? null : timeZoneId.Trim();
        lock (_gate)
        {
            var user = _document.Users.FirstOrDefault(u => u.Id == userId);
            if (user is null)
            {
                return false;
            }

            user.TimeZoneId = normalized;
            user.UpdatedUtc = DateTimeOffset.UtcNow;
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public void ConfigureEmailNotifications(string smtpHost, int? smtpPort, string? username, string? password, bool useSsl, string fromEmail, string toEmail)
    {
        lock (_gate)
        {
            var sender = new NotificationSender
            {
                Name = "Email",
                Kind = NotificationEndpointKind.Email,
                Email = new EmailNotificationSettings
                {
                    SenderName = "Matmon",
                    SenderEmail = (fromEmail ?? string.Empty).Trim(),
                    SmtpHost = (smtpHost ?? string.Empty).Trim(),
                    SmtpPort = smtpPort ?? 587,
                    UseSsl = useSsl,
                    Username = string.IsNullOrWhiteSpace(username) ? null : username.Trim(),
                    Password = string.IsNullOrWhiteSpace(password) ? null : password
                }
            };
            _document.NotificationSenders.Add(sender);

            var receiver = new NotificationReceiver
            {
                Name = $"Email ({(toEmail ?? string.Empty).Trim()})",
                Kind = NotificationEndpointKind.Email,
                Target = (toEmail ?? string.Empty).Trim()
            };
            _document.NotificationReceivers.Add(receiver);

            var rule = new NotificationRule
            {
                Name = "Default alerts",
                ChannelKind = NotificationChannelKind.Email,
                SenderId = sender.Id,
                ReceiverId = receiver.Id,
                Recipient = receiver.Target,
                TriggerStates = { SensorState.Warning, SensorState.Critical }
            };
            _document.NotificationRules.Add(rule);

            QueueSave(SavePriority.Configuration);
        }
    }

    public bool DeleteElement(Guid id)
    {
        List<Guid> removedSensorIds;
        lock (_gate)
        {
            if (_document.RootProbe.Id == id)
            {
                return false;
            }

            var target = FindElement(id);
            if (target is null)
            {
                return false;
            }

            if (target is SensorElement sensor &&
                string.Equals(sensor.SensorTypeKey, ProbeHeartbeatSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Capture the sensor ids in the subtree so their telemetry can be purged after removal.
            removedSensorIds = EnumerateElements(target).OfType<SensorElement>().Select(element => element.Id).ToList();

            var removedIds = EnumerateElements(target).Select(element => element.Id).ToHashSet();
            var removed = RemoveChild(_document.RootProbe, id);
            if (!removed)
            {
                return false;
            }

            CloseAlertsOfRemovedElementsLocked(removedIds.Contains, DateTimeOffset.UtcNow);
            QueueSave(SavePriority.Configuration);
        }

        // Purge outside the gate: SQLite I/O must not block the workspace lock, and the GUID ids can
        // never be reused, so there is no race with a concurrent re-create.
        foreach (var sensorId in removedSensorIds)
        {
            _telemetry.PurgeSensor(sensorId);
        }

        return true;
    }

    public IReadOnlyList<SensorElement> ResolveTargetSensors(string? targetToken)
    {
        lock (_gate)
        {
            if (MonitoringTargetResolver.TagName(targetToken) is { } tag)
            {
                var matches = new List<SensorElement>();
                foreach (var sensor in EnumerateElements(_document.RootProbe).OfType<SensorElement>())
                {
                    var effective = MonitoringTagResolver.ResolveEffective(BuildLineage(sensor));
                    if (MonitoringTagResolver.HasTag(effective, tag))
                    {
                        matches.Add(sensor);
                    }
                }

                return matches;
            }

            if (MonitoringTargetResolver.ElementId(targetToken) is { } id &&
                FindElementInternal(id) is { } element)
            {
                return EnumerateElements(element).OfType<SensorElement>().ToArray();
            }

            return [];
        }
    }

    public bool DeleteTemplate(Guid id)
    {
        lock (_gate)
        {
            var template = _document.Templates.FirstOrDefault(candidate => candidate.Id == id);
            if (template is null)
            {
                return false;
            }

            _document.Templates.Remove(template);

            foreach (var element in EnumerateElements(_document.RootProbe))
            {
                element.AppliedTemplateIds.RemoveAll(templateId => templateId == id);
            }

            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool DeleteNotificationSender(Guid id)
    {
        lock (_gate)
        {
            if (_document.NotificationRules.Any(rule => rule.SenderId == id))
            {
                return false;
            }

            var sender = _document.NotificationSenders.FirstOrDefault(candidate => candidate.Id == id);
            if (sender is null)
            {
                return false;
            }

            _document.NotificationSenders.Remove(sender);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool DeleteNotificationReceiver(Guid id)
    {
        lock (_gate)
        {
            if (_document.NotificationRules.Any(rule => rule.ReceiverId == id))
            {
                return false;
            }

            var receiver = _document.NotificationReceivers.FirstOrDefault(candidate => candidate.Id == id);
            if (receiver is null)
            {
                return false;
            }

            _document.NotificationReceivers.Remove(receiver);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool DeleteNotificationRule(Guid id)
    {
        lock (_gate)
        {
            var rule = _document.NotificationRules.FirstOrDefault(candidate => candidate.Id == id);
            if (rule is null)
            {
                return false;
            }

            _document.NotificationRules.Remove(rule);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool MoveElement(Guid elementId, Guid newParentId)
    {
        lock (_gate)
        {
            if (_document.RootProbe.Id == elementId)
            {
                return false;
            }

            var element = FindElement(elementId);
            if (element is null)
            {
                return false;
            }

            if (element is MonitoringContainerElement container &&
                EnumerateElements(container).Any(candidate => candidate.Id == newParentId))
            {
                return false;
            }

            var oldParent = FindParentContainer(_document.RootProbe, elementId);
            var newParent = ResolveParentContainer(newParentId, GetAllowedParentKinds(element));

            if (oldParent is null)
            {
                return false;
            }

            if (oldParent.Id == newParent.Id)
            {
                return true;
            }

            if (!oldParent.Children.Remove(element))
            {
                return false;
            }

            AddChild(newParent, element);
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public bool MoveElementBefore(Guid elementId, Guid siblingId)
    {
        return MoveElementRelative(elementId, siblingId, before: true);
    }

    public bool MoveElementAfter(Guid elementId, Guid siblingId)
    {
        return MoveElementRelative(elementId, siblingId, before: false);
    }

    public bool SetSensorPaused(Guid sensorId, bool paused, string? by = null)
    {
        lock (_gate)
        {
            var sensor = EnumerateElements(_document.RootProbe)
                .OfType<SensorElement>()
                .FirstOrDefault(candidate => candidate.Id == sensorId);

            if (sensor is null)
            {
                return false;
            }

            if (sensor.IsPaused == paused)
            {
                return true;
            }

            sensor.IsPaused = paused;
            var now = DateTimeOffset.UtcNow; // one moment: the pause and the alert it resolves

            if (paused)
            {
                ResolveAlertsForElement(sensor.Id, now, "sensor paused");
            }

            AddEvent(new MonitoringEvent
            {
                TimestampUtc = now,
                Kind = paused ? MonitoringEventKind.Paused : MonitoringEventKind.Resumed,
                ElementId = sensor.Id,
                ElementKind = sensor.Kind,
                ElementName = sensor.Name,
                ElementPath = GetElementPath(sensor),
                State = paused ? SensorState.Paused : SensorState.Healthy,
                Message = (paused ? "Sensor paused" : "Sensor resumed") + (string.IsNullOrWhiteSpace(by) ? string.Empty : $" by {by.Trim()}"),
                Actor = string.IsNullOrWhiteSpace(by) ? null : by.Trim()
            });

            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public int SetElementPaused(Guid elementId, bool paused, string? by = null)
    {
        lock (_gate)
        {
            var element = EnumerateElements(_document.RootProbe)
                .FirstOrDefault(candidate => candidate.Id == elementId);
            if (element is null)
            {
                return 0;
            }

            var now = DateTimeOffset.UtcNow;
            var changed = 0;

            // Pausing/resuming a container cascades to every sensor in its subtree; for a sensor
            // its subtree is just itself, so this also handles the single-sensor case.
            foreach (var sensor in EnumerateElements(element).OfType<SensorElement>())
            {
                if (sensor.IsPaused == paused)
                {
                    continue;
                }

                sensor.IsPaused = paused;

                if (paused)
                {
                    ResolveAlertsForElement(sensor.Id, now, "sensor paused");
                }

                AddEvent(new MonitoringEvent
                {
                    TimestampUtc = now,
                    Kind = paused ? MonitoringEventKind.Paused : MonitoringEventKind.Resumed,
                    ElementId = sensor.Id,
                    ElementKind = sensor.Kind,
                    ElementName = sensor.Name,
                    ElementPath = GetElementPath(sensor),
                    State = paused ? SensorState.Paused : SensorState.Healthy,
                    Message = (paused ? "Sensor paused" : "Sensor resumed") + (string.IsNullOrWhiteSpace(by) ? string.Empty : $" by {by.Trim()}"),
                    Actor = string.IsNullOrWhiteSpace(by) ? null : by.Trim()
                });

                changed++;
            }

            if (changed > 0)
            {
                QueueSave(SavePriority.Configuration);
            }

            return changed;
        }
    }

    private bool MoveElementRelative(Guid elementId, Guid siblingId, bool before)
    {
        lock (_gate)
        {
            if (_document.RootProbe.Id == elementId || elementId == siblingId)
            {
                return false;
            }

            var element = FindElement(elementId);
            var sibling = FindElement(siblingId);
            if (element is null || sibling is null)
            {
                return false;
            }

            if (element is MonitoringContainerElement container &&
                EnumerateElements(container).Any(candidate => candidate.Id == siblingId))
            {
                return false;
            }

            var oldParent = FindParentContainer(_document.RootProbe, elementId);
            var newParent = FindParentContainer(_document.RootProbe, siblingId);
            if (oldParent is null || newParent is null)
            {
                return false;
            }

            if (!GetAllowedParentKinds(element).Contains(newParent.Kind))
            {
                return false;
            }

            var sourceIndex = oldParent.Children.FindIndex(candidate => candidate.Id == elementId);
            var targetIndex = newParent.Children.FindIndex(candidate => candidate.Id == siblingId);
            if (sourceIndex < 0 || targetIndex < 0)
            {
                return false;
            }

            if (!oldParent.Children.Remove(element))
            {
                return false;
            }

            if (ReferenceEquals(oldParent, newParent) && targetIndex > sourceIndex)
            {
                targetIndex--;
            }

            var insertIndex = before ? targetIndex : targetIndex + 1;
            insertIndex = Math.Clamp(insertIndex, 0, newParent.Children.Count);
            newParent.Children.Insert(insertIndex, element);
            element.ParentId = newParent.Id;
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public void SyncAlerts(IEnumerable<MonitoringAlertCandidate> activeAlerts, DateTimeOffset now)
    {
        lock (_gate)
        {
            EnsureDefaultAlertCollection();

            var activeAlertList = activeAlerts.ToList();
            var activeByElementId = activeAlertList.ToDictionary(candidate => candidate.ElementId);
            var changed = false;

            foreach (var candidate in activeAlertList)
            {
                // First / last seen are the time of the CHECK that showed the problem. They used to be the moment the
                // dashboard was opened, so every visit moved "last seen" to now even when the sensor last ran an hour ago.
                var seen = candidate.ObservedUtc is { } observed && observed <= now ? observed : now;

                // Muted element: suppress - don't raise (nor keep) an active alert for it while the mute holds.
                if (IsElementMutedLocked(candidate.ElementId, now))
                {
                    continue;
                }

                var existing = _document.Alerts.FirstOrDefault(alert => alert.IsActive && alert.ElementId == candidate.ElementId);
                // A sensor whose alert delay has not run out yet stays without an alert here too: this path does not
                // notify, so an alert it raised first would be found by the poll path as already existing and the
                // notification would never go out.
                if (existing is null && FindElementInternal(candidate.ElementId) is SensorElement delayed && IsAlertDelayPendingLocked(delayed, now))
                {
                    continue;
                }

                // Same for a maintenance window and a dependency that still has to be checked - see the poll path.
                if (existing is null && ActiveMaintenanceLocked(candidate.ElementId, now) is not null)
                {
                    continue;
                }

                if (existing is null && FindElementInternal(candidate.ElementId) is SensorElement dependent && IsDependencyCheckPendingLocked(dependent, now))
                {
                    continue;
                }

                if (existing is null)
                {
                    _document.Alerts.Add(new MonitoringAlert
                    {
                        ElementId = candidate.ElementId,
                        ElementKind = candidate.ElementKind,
                        ElementName = candidate.ElementName,
                        ElementPath = candidate.ElementPath,
                        State = candidate.State,
                        Message = candidate.Message,
                        FirstSeenUtc = seen,
                        LastSeenUtc = seen
                    });
                    AddEvent(new MonitoringEvent
                    {
                        TimestampUtc = seen,
                        Kind = MonitoringEventKind.AlertRaised,
                        ElementId = candidate.ElementId,
                        ElementKind = candidate.ElementKind,
                        ElementName = candidate.ElementName,
                        ElementPath = candidate.ElementPath,
                        State = candidate.State,
                        Message = candidate.Message
                    });
                    changed = true;
                    continue;
                }

                if (existing.ElementKind != candidate.ElementKind)
                {
                    existing.ElementKind = candidate.ElementKind;
                    changed = true;
                }

                if (!string.Equals(existing.ElementName, candidate.ElementName, StringComparison.Ordinal))
                {
                    existing.ElementName = candidate.ElementName;
                    changed = true;
                }

                if (!string.Equals(existing.ElementPath, candidate.ElementPath, StringComparison.Ordinal))
                {
                    existing.ElementPath = candidate.ElementPath;
                    changed = true;
                }

                if (existing.State != candidate.State)
                {
                    existing.State = candidate.State;
                    changed = true;
                }

                if (!string.Equals(existing.Message, candidate.Message, StringComparison.Ordinal))
                {
                    existing.Message = candidate.Message;
                    changed = true;
                }

                if (existing.RecoveredUtc is not null)
                {
                    existing.RecoveredUtc = null; // alarming again before it was worked off
                    changed = true;
                }

                // Never backwards: the poll path may already have recorded a newer check.
                if (seen > existing.LastSeenUtc)
                {
                    existing.LastSeenUtc = seen;
                }
            }

            foreach (var alert in _document.Alerts.Where(alert => alert.IsActive))
            {
                // Held by a down dependency: Unknown, not recovered - its alert stays as it was.
                if (activeByElementId.ContainsKey(alert.ElementId) || _heldByDependency.ContainsKey(alert.ElementId))
                {
                    continue;
                }

                // Alerta-style: only an acknowledged alert is auto-resolved on recovery.
                // An unacknowledged one is flagged recovered but stays open until worked off.
                if (alert.IsAcknowledged)
                {
                    alert.RecoveredUtc ??= now;
                    alert.ResolvedUtc = now;
                    AddEvent(new MonitoringEvent
                    {
                        TimestampUtc = now,
                        Kind = MonitoringEventKind.AlertResolved,
                        ElementId = alert.ElementId,
                        ElementKind = alert.ElementKind,
                        ElementName = alert.ElementName,
                        ElementPath = alert.ElementPath,
                        State = alert.State,
                        Message = alert.Message
                    });
                    changed = true;
                }
                else if (alert.RecoveredUtc is null)
                {
                    alert.RecoveredUtc = now;
                    changed = true;
                }
            }

            if (changed)
            {
                QueueSave(SavePriority.Telemetry);
            }
        }
    }

    public string RotateProbeToken(Guid probeId)
    {
        lock (_gate)
        {
            var probe = EnumerateElements(_document.RootProbe)
                .OfType<ProbeElement>()
                .FirstOrDefault(candidate => candidate.Id == probeId);

            if (probe is null)
            {
                throw new InvalidOperationException($"Probe '{probeId}' does not exist.");
            }

            if (probe.ParentId is null)
            {
                throw new InvalidOperationException("This instance's own probe has no token - it does not connect from outside.");
            }

            probe.EnrollmentToken = CreateToken();
            QueueSave(SavePriority.Configuration);
            return probe.EnrollmentToken;
        }
    }

    public bool TryValidateProbe(string probeId, string? probeToken)
    {
        if (string.IsNullOrWhiteSpace(probeId))
        {
            return false;
        }

        lock (_gate)
        {
            // An agent authenticates exactly like a remote probe, with the identity on its host.
            if (FindAgentHostLocked(probeId) is { Agent: { } agent })
            {
                return !string.IsNullOrEmpty(agent.Token) && !string.IsNullOrEmpty(probeToken) && FixedTimeEquals(agent.Token, probeToken);
            }

            var probe = EnumerateElements(_document.RootProbe)
                .OfType<ProbeElement>()
                .FirstOrDefault(candidate => string.Equals(candidate.ProbeId, probeId, StringComparison.OrdinalIgnoreCase));

            // The root is this instance itself: it runs in-process and never calls /api/probes/*. It must never pass,
            // even when the element editor gave it a token - its assignments are every local sensor with its
            // credentials inlined.
            if (probe is null || probe.ParentId is null)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(probe.EnrollmentToken))
            {
                // A probe with no enrollment token is only ever the local root/master probe, which
                // executes in-process and never calls the remote /api/probes/* endpoints. Refusing it
                // here closes an anonymous auth bypass (previously any token - or none - was accepted).
                return false;
            }

            return !string.IsNullOrEmpty(probeToken) && FixedTimeEquals(probe.EnrollmentToken, probeToken);
        }
    }

    private static bool FixedTimeEquals(string expected, string provided)
    {
        // Constant-time comparison so a probe token cannot be recovered by timing the response.
        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(expected);
        var providedBytes = System.Text.Encoding.UTF8.GetBytes(provided);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public void Save()
    {
        QueueSave(SavePriority.Configuration);
    }

    public void Dispose()
    {
        lock (_saveGate)
        {
            _disposed = true;
            _saveTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            while (_saveInProgress)
            {
                Monitor.Wait(_saveGate);
            }
        }

        try
        {
            FlushPendingSave();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to flush workspace during shutdown");
        }

        _saveTimer.Dispose();
    }

    private MonitoringWorkspaceSnapshot CreateSnapshot()
    {
        // Snapshot the mutable collections (cheap - .ToArray() of small lists) so consumers that
        // enumerate them (e.g. .Workspace.Alerts) can't hit a "collection modified" while the polling
        // path adds/removes alerts. RootProbe stays live: cloning the whole tree on every getter call
        // would be O(n²) on pages that read .SensorDefinitions/.Templates per element. Deeply tree-
        // walking consumers (the dashboard) use GetWorkspaceClone() instead.
        return new MonitoringWorkspaceSnapshot(
            _document.RootProbe,
            _document.Templates.ToArray(),
            _document.SensorDefinitions.ToArray(),
            _document.NotificationConfiguration,
            _document.NotificationSenders.ToArray(),
            _document.NotificationReceivers.ToArray(),
            _document.NotificationRules.ToArray(),
            _document.Alerts.ToArray());
    }

    /// <summary>
    /// A fully detached workspace snapshot with a <b>deep-cloned</b> element tree and templates, for
    /// consumers that walk the whole tree (the dashboard) and must not race concurrent edits.
    /// </summary>
    public MonitoringWorkspaceSnapshot GetWorkspaceClone()
    {
        lock (_gate)
        {
            return new MonitoringWorkspaceSnapshot(
                (ProbeElement)_document.RootProbe.Clone(),
                _document.Templates.Select(template => template.Clone()).ToArray(),
                _document.SensorDefinitions.ToArray(),
                _document.NotificationConfiguration,
                _document.NotificationSenders.ToArray(),
                _document.NotificationReceivers.ToArray(),
                _document.NotificationRules.ToArray(),
                _document.Alerts.ToArray());
        }
    }


    private void EnsureDefaultProbeMetadata(bool createSystemSensors)
    {
        lock (_gate)
        {
            EnsureProbeMetadataRecursive(_document.RootProbe, isRoot: true);
            EnsureAgentHostsLocked();
            if (createSystemSensors)
            {
                EnsureProbeHeartbeatSensorsRecursive(_document.RootProbe, isRoot: true);
                EnsureProbeHealthSensorsRecursive(_document.RootProbe);
            }
        }
    }

    private void EnsureDefaultDockerSecondaryProbe()
    {
        const string probeId = "probe-01";
        const string probeName = "Remote Probe 01";
        const string probeToken = "probe-01-token";

        var probe = EnumerateElements(_document.RootProbe)
            .OfType<ProbeElement>()
            .FirstOrDefault(candidate => string.Equals(candidate.ProbeId, probeId, StringComparison.OrdinalIgnoreCase));

        if (probe is null)
        {
            probe = new ProbeElement(probeName)
            {
                ProbeId = probeId,
                EnrollmentToken = probeToken,
                Description = "Local Docker secondary probe"
            };
            AddChild(_document.RootProbe, probe);
        }
        else if (!string.Equals(probe.EnrollmentToken, probeToken, StringComparison.Ordinal))
        {
            // The local Docker secondary pairs with this well-known token (compose env
            // Matmon__ProbeToken: probe-01-token). Repair any stale/rotated token so an
            // existing bind-mounted workspace still authenticates the compose probe.
            probe.EnrollmentToken = probeToken;
        }

        if (string.IsNullOrWhiteSpace(probe.Name))
        {
            probe.Name = probeName;
        }

        probe.ParentId = _document.RootProbe.Id;
        EnsureProbeMetadataRecursive(probe);
        EnsureProbeHeartbeatSensor(probe);
        EnsureProbeHealthSensor(probe);
        EnsureDefaultDockerSecondaryTestSensor(probe);
    }

    private static void EnsureDefaultDockerSecondaryTestSensor(ProbeElement probe)
    {
        const string sensorName = "Secondary -> Primary Port 8099";

        var sensor = probe.Children
            .OfType<SensorElement>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Name, sensorName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.SensorTypeKey, TcpPortSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement(sensorName, TcpPortSensorExecutor.Definition.Key, "primary")
            {
                Description = "Local Docker secondary execution test"
            };
            AddChild(probe, sensor);
        }

        sensor.ParentId = probe.Id;
        sensor.SensorTypeKey = TcpPortSensorExecutor.Definition.Key;
        sensor.Target = "primary";
        sensor.Settings.Parameters["tcp.port"] = "8099";
        sensor.Settings.Parameters["tcp.expectedOpen"] = "true";
        sensor.Settings.Timeout ??= TimeSpan.FromSeconds(3);
    }

    // The protector defaults to the instance-bound DataProtection key; a passphrase-derived protector is passed
    // when (un)sealing a PORTABLE cloud backup so its secrets round-trip across instances (see CreateBackupBytes).
    private void HydrateCredentialBundles(WorkspaceDocument document, IDataProtector? protector = null)
    {
        var secretProtector = protector ?? _credentialProtector;
        foreach (var settings in EnumerateSettings(document))
        {
            foreach (var credential in settings.Credentials)
            {
                if (credential.Values.Count > 0 || string.IsNullOrWhiteSpace(credential.ProtectedValues))
                {
                    continue;
                }

                try
                {
                    var payload = secretProtector.Unprotect(credential.ProtectedValues);
                    var values = JsonSerializer.Deserialize<Dictionary<string, string>>(payload, FileSerializerOptions);
                    credential.Values = values is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
                    credential.HydrationFailed = false;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to decrypt credential bundle {CredentialId}", credential.Id);
                    credential.Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    // Preserve the stored ciphertext: a transient decrypt failure (e.g. missing
                    // DataProtection keys) must not be re-encrypted as an empty payload on the next save.
                    credential.HydrationFailed = true;
                }
            }
        }

        HydrateNotificationSecrets(document, secretProtector);
        HydrateSecretParameters(document, secretProtector);
    }

    // ---- Secret sensor PARAMETERS (e.g. an inline "winrm.password") are DataProtection-encrypted at rest ----
    // Credential bundles were encrypted, but a password typed straight into a sensor's own parameter fields
    // sat in workspace.json in the clear. Parameters are a plain string dictionary, so the ciphertext lives in
    // the value itself behind a marker: the in-memory document always holds the plaintext (executors, the probe
    // assignment path and the editors read it unchanged) and only the serialized form is sealed.
    public const string ProtectedParameterPrefix = "enc:dp1:";

    private static readonly string[] SecretParameterSuffixes = ["password", "secret", "apikey", "token", "passphrase", "privatekey", "community"];

    /// <summary>
    /// A parameter is secret when a sensor type DECLARES it so (<see cref="SensorParameterKind.Secret"/>) - or
    /// when its name says so: a retired type's parameters, or ones a user typed by key, are not in any
    /// definition, and guessing "not secret" there is the expensive mistake.
    /// </summary>
    public static bool IsSecretParameter(string key, IReadOnlySet<string> declaredSecretKeys)
    {
        if (declaredSecretKeys.Contains(key))
        {
            return true;
        }

        var name = key[(key.LastIndexOf('.') + 1)..];
        return SecretParameterSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> DeclaredSecretParameterKeys(WorkspaceDocument document) =>
        (document.SensorDefinitions ?? [])
            .SelectMany(definition => definition.Parameters)
            .Where(parameter => parameter.Kind == SensorParameterKind.Secret)
            .Select(parameter => parameter.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void ProtectSecretParameters(WorkspaceDocument document, IDataProtector secretProtector)
    {
        var declared = DeclaredSecretParameterKeys(document);
        foreach (var settings in EnumerateSettings(document))
        {
            foreach (var (key, value) in settings.Parameters.ToArray())
            {
                // Already sealed = a value that failed to decrypt on load: keep that ciphertext, never re-seal it.
                if (string.IsNullOrEmpty(value) ||
                    value.StartsWith(ProtectedParameterPrefix, StringComparison.Ordinal) ||
                    !IsSecretParameter(key, declared))
                {
                    continue;
                }

                try
                {
                    settings.Parameters[key] = ProtectedParameterPrefix + secretProtector.Protect(value);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to protect secret parameter {Key}", key);
                }
            }
        }
    }

    private void HydrateSecretParameters(WorkspaceDocument document, IDataProtector secretProtector)
    {
        foreach (var settings in EnumerateSettings(document))
        {
            foreach (var (key, value) in settings.Parameters.ToArray())
            {
                if (string.IsNullOrEmpty(value) || !value.StartsWith(ProtectedParameterPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    settings.Parameters[key] = secretProtector.Unprotect(value[ProtectedParameterPrefix.Length..]);
                }
                catch (Exception ex)
                {
                    // Keep the ciphertext (see ProtectSecretParameters): a missing key ring must not turn into
                    // the secret being re-saved as garbage - the sensor fails visibly until it is re-entered.
                    _logger.LogWarning(ex, "Failed to decrypt secret parameter {Key}", key);
                }
            }
        }
    }

    // ---- Notification secrets (SMTP passwords, webhook secrets) are DataProtection-encrypted at rest ----
    // Same protect-before-save / hydrate-after-load lifecycle as credential bundles, so they never hit
    // workspace.json in plaintext. A "slot" is one secret + its ciphertext field on a settings object.
    private sealed record SecretSlot(Func<string?> GetPlain, Action<string?> SetPlain, Func<string?> GetCipher, Action<string?> SetCipher, Func<bool> GetFailed, Action<bool> SetFailed);

    private static IEnumerable<SecretSlot> EnumerateNotificationSecrets(WorkspaceDocument document)
    {
        static SecretSlot Email(EmailNotificationSettings e) => new(
            () => e.Password, v => e.Password = v, () => e.ProtectedPassword, v => e.ProtectedPassword = v,
            () => e.PasswordHydrationFailed, v => e.PasswordHydrationFailed = v);
        static SecretSlot Webhook(WebhookNotificationSettings w) => new(
            () => w.Secret, v => w.Secret = v, () => w.ProtectedSecret, v => w.ProtectedSecret = v,
            () => w.SecretHydrationFailed, v => w.SecretHydrationFailed = v);

        yield return Email(document.NotificationConfiguration.Email);
        yield return Webhook(document.NotificationConfiguration.Webhook);
        foreach (var sender in document.NotificationSenders)
        {
            yield return Email(sender.Email);
            yield return Webhook(sender.Webhook);
        }
        foreach (var receiver in document.NotificationReceivers)
        {
            yield return new SecretSlot(
                () => receiver.Secret, v => receiver.Secret = v, () => receiver.ProtectedSecret, v => receiver.ProtectedSecret = v,
                () => receiver.SecretHydrationFailed, v => receiver.SecretHydrationFailed = v);
        }
        // Backup-job passphrases (for portable scheduled cloud backups) ride the same DP protect/hydrate lifecycle.
        foreach (var job in document.BackupJobs ?? [])
        {
            yield return new SecretSlot(
                () => job.Passphrase, v => job.Passphrase = v, () => job.ProtectedPassphrase, v => job.ProtectedPassphrase = v,
                () => job.PassphraseHydrationFailed, v => job.PassphraseHydrationFailed = v);
            // ...and an SMB destination's password.
            yield return new SecretSlot(
                () => job.SmbPassword, v => job.SmbPassword = v, () => job.ProtectedSmbPassword, v => job.ProtectedSmbPassword = v,
                () => job.SmbPasswordHydrationFailed, v => job.SmbPasswordHydrationFailed = v);
        }
        // The instance's backup passphrase (System > Backup > Settings).
        if (document.BackupSettings is { } backup)
        {
            yield return new SecretSlot(
                () => backup.Passphrase, v => backup.Passphrase = v, () => backup.ProtectedPassphrase, v => backup.ProtectedPassphrase = v,
                () => backup.PassphraseHydrationFailed, v => backup.PassphraseHydrationFailed = v);
        }
        // The trap communities: the passwords of SNMPv1/v2c traps.
        if (document.SnmpTraps is { } trapSettings)
        {
            yield return new SecretSlot(
                () => trapSettings.Communities, v => trapSettings.Communities = v, () => trapSettings.ProtectedCommunities, v => trapSettings.ProtectedCommunities = v,
                () => trapSettings.CommunitiesHydrationFailed, v => trapSettings.CommunitiesHydrationFailed = v);
        }
        // SNMPv3 trap users: their authentication and privacy passwords.
        foreach (var user in document.SnmpTraps?.V3Users ?? [])
        {
            yield return new SecretSlot(
                () => user.AuthPassword, v => user.AuthPassword = v, () => user.ProtectedAuthPassword, v => user.ProtectedAuthPassword = v,
                () => user.AuthPasswordHydrationFailed, v => user.AuthPasswordHydrationFailed = v);
            yield return new SecretSlot(
                () => user.PrivPassword, v => user.PrivPassword = v, () => user.ProtectedPrivPassword, v => user.ProtectedPrivPassword = v,
                () => user.PrivPasswordHydrationFailed, v => user.PrivPasswordHydrationFailed = v);
        }
    }

    private void HydrateNotificationSecrets(WorkspaceDocument document, IDataProtector? protector = null)
    {
        var secretProtector = protector ?? _credentialProtector;
        foreach (var slot in EnumerateNotificationSecrets(document))
        {
            var cipher = slot.GetCipher();
            if (string.IsNullOrWhiteSpace(cipher))
            {
                // No ciphertext: either no secret, or a legacy plaintext still sitting in the plain field
                // (from before encryption existed) - leave it, it gets protected on the next save.
                slot.SetFailed(false);
                continue;
            }

            try
            {
                slot.SetPlain(secretProtector.Unprotect(cipher));
                slot.SetFailed(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to decrypt a notification secret");
                slot.SetPlain(null);
                slot.SetFailed(true); // keep the ciphertext; don't overwrite it with an encryption of empty
            }
        }
    }

    private void ProtectNotificationSecrets(WorkspaceDocument document, IDataProtector? protector = null)
    {
        var secretProtector = protector ?? _credentialProtector;
        foreach (var slot in EnumerateNotificationSecrets(document))
        {
            if (slot.GetFailed())
            {
                continue; // decryption failed on load - leave the stored ciphertext intact
            }

            var plain = slot.GetPlain();
            if (string.IsNullOrEmpty(plain))
            {
                slot.SetCipher(null); // secret cleared
                continue;
            }

            try
            {
                slot.SetCipher(secretProtector.Protect(plain));
                slot.SetPlain(null); // never serialize the plaintext; hydrate restores it after the write
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to protect a notification secret");
            }
        }
    }

    private void ProtectCredentialBundles(WorkspaceDocument document, IDataProtector? protector = null)
    {
        var secretProtector = protector ?? _credentialProtector;
        foreach (var settings in EnumerateSettings(document))
        {
            foreach (var credential in settings.Credentials)
            {
                if (credential.HydrationFailed)
                {
                    // Decryption failed at load; keep the original ciphertext untouched rather than
                    // clobbering it with an encryption of the empty in-memory Values.
                    continue;
                }

                try
                {
                    var payload = JsonSerializer.Serialize(credential.Values, FileSerializerOptions);
                    credential.ProtectedValues = secretProtector.Protect(payload);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to protect credential bundle {CredentialId}", credential.Id);
                }
            }
        }

        ProtectNotificationSecrets(document, secretProtector);
        ProtectSecretParameters(document, secretProtector);
    }

    private static IEnumerable<MonitoringSettings> EnumerateSettings(WorkspaceDocument document)
    {
        yield return document.RootProbe.Settings;

        foreach (var element in EnumerateElements(document.RootProbe))
        {
            yield return element.Settings;
        }

        foreach (var template in document.Templates)
        {
            yield return template.Settings;
        }
    }

    private void EnsureDefaultTemplates()
    {
        lock (_gate)
        {
            // Only the generic small-office/home-lab presets are seeded. The Windows Health,
            // Synology NAS and Proxmox PVE templates were workarounds from before those got
            // dedicated full sensors (windows-health / synology-health / proxmox-health) - they're
            // redundant now, so they're no longer seeded (existing copies stay deletable).
            EnsureSmallOfficeHomeLabTemplates();
        }
    }

    private void EnsureDefaultNotificationConfiguration()
    {
        lock (_gate)
        {
            _document.NotificationConfiguration ??= new NotificationWorkspaceConfiguration();
            _document.NotificationConfiguration.Email ??= new EmailNotificationSettings();
            _document.NotificationConfiguration.Webhook ??= new WebhookNotificationSettings();
            _document.NotificationSenders ??= [];
            _document.NotificationReceivers ??= [];
            _document.NotificationRules ??= [];

            // A clean install starts with no senders/receivers/rules - the user sets up
            // notifications themselves (no example.local demo data). Existing rules are still
            // fixed up below, and ResolveReceiverIdForRule creates a receiver on demand.
            foreach (var rule in _document.NotificationRules)
            {
                if (rule.TriggerStates.Count == 0)
                {
                    rule.TriggerStates.Add(SensorState.Warning);
                    rule.TriggerStates.Add(SensorState.Critical);
                }

                // No sender is a deliberate state - the workspace's default SMTP (the seeded default rule has none).
                // Only a sender that no longer exists is cleared; this used to hand every sender-less rule "the first
                // sender there is", so the default rule became a webhook rule as soon as a webhook sender existed and
                // its e-mail alerts stopped (migration 8 repairs that).
                if (rule.SenderId is Guid senderId && _document.NotificationSenders.All(sender => sender.Id != senderId))
                {
                    rule.SenderId = null;
                }

                // A built-in (virtual) receiver like "All users" is not in NotificationReceivers, so guard it
                // explicitly - otherwise the fixup would clobber every rule that targets it on each load.
                if (rule.ReceiverId is null ||
                    (!NotificationReceiverDefaults.IsBuiltIn(rule.ReceiverId) &&
                        _document.NotificationReceivers.All(receiver => receiver.Id != rule.ReceiverId)))
                {
                    rule.ReceiverId = ResolveReceiverIdForRule(rule.ChannelKind, rule.Recipient);
                }

                SynchronizeLegacyRuleFields(rule);
            }
        }
    }

    // Seeds one "works out of the box" rule on a fresh install so the instance alerts as soon as e-mail is
    // configured: all sensors, Warning + Critical, to every user's address (built-in "All users" receiver),
    // with NO fixed sender - it falls back to the workspace default SMTP, so it stays inert until an admin
    // sets up SMTP (or points it at the Cloud sender) and then delivers automatically without editing the rule.
    private void SeedDefaultNotificationRuleLocked()
    {
        _document.NotificationRules ??= [];
        // The browser notification rule (migration 10 adds it to a fresh document before setup) does not count: it must not
        // keep the e-mail default from being seeded.
        var browserSender = EnsureBrowserPushSenderLocked();
        if (_document.NotificationRules.Any(rule => rule.SenderId != browserSender.Id))
        {
            EnsureBrowserPushRuleLocked();
            return;
        }

        _document.NotificationRules.Add(new NotificationRule
        {
            Name = "Default alerts",
            Enabled = true,
            ChannelKind = NotificationChannelKind.Email,
            SenderId = null,
            ReceiverId = NotificationReceiverDefaults.AllUsersReceiverId,
            TargetElementId = null,
            IncludeDescendants = true,
            TriggerStates = { SensorState.Warning, SensorState.Critical },
            CooldownMinutes = 15,
            Threshold = 5
        });
        EnsureBrowserPushRuleLocked();
    }

    private void EnsureDefaultUsers()
    {
        _document.Users ??= [];

        if (_document.Users.Count > 0)
        {
            if (!_document.Users.Any(user => user.IsEnabled && user.Role == MatmonUserRole.Admin))
            {
                _document.Users[0].Role = MatmonUserRole.Admin;
                _document.Users[0].IsEnabled = true;
                _document.Users[0].UpdatedUtc = DateTimeOffset.UtcNow;
            }

            // An install that already has an account is past first-run setup - mark it so the setup
            // wizard never hijacks a configured instance (migration for pre-setup workspaces).
            _document.SetupCompletedUtc ??= DateTimeOffset.UtcNow;
            return;
        }

        // No accounts yet. If an admin was provisioned via Matmon__Auth__* (headless/automated
        // deploy), seed it and treat setup as done. Otherwise leave the workspace account-less so
        // the first-run setup wizard forces account creation on first launch.
        if (string.IsNullOrWhiteSpace(_authOptions.Username) || string.IsNullOrWhiteSpace(_authOptions.Password))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var seededUsername = _authOptions.Username.Trim();
        _document.Users.Add(new MatmonUser
        {
            Username = seededUsername,
            Email = seededUsername.Contains('@') ? seededUsername : string.Empty,
            PasswordHash = MatmonPasswordHasher.Hash(_authOptions.Password),
            Role = MatmonUserRole.Admin,
            IsEnabled = true,
            CreatedUtc = now,
            UpdatedUtc = now
        });
        _document.SetupCompletedUtc = now;
        SeedDefaultNotificationRuleLocked();
    }

    public bool IsSetupRequired()
    {
        lock (_gate)
        {
            EnsureDefaultUsers();
            return _document.SetupCompletedUtc is null;
        }
    }

    public MatmonUser CompleteInitialSetup(string email, string password)
    {
        var normalizedEmail = (email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedEmail) || !normalizedEmail.Contains('@'))
        {
            throw new InvalidOperationException("A valid e-mail address is required.");
        }

        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            throw new InvalidOperationException("The password must be at least 8 characters.");
        }

        lock (_gate)
        {
            EnsureDefaultUsers();
            if (_document.SetupCompletedUtc is not null)
            {
                throw new InvalidOperationException("Setup has already been completed.");
            }

            var now = DateTimeOffset.UtcNow;
            var admin = new MatmonUser
            {
                Username = normalizedEmail,
                Email = normalizedEmail,
                PasswordHash = MatmonPasswordHasher.Hash(password),
                Role = MatmonUserRole.Admin,
                IsEnabled = true,
                CreatedUtc = now,
                UpdatedUtc = now
            };
            _document.Users.Add(admin);
            _document.SetupCompletedUtc = now;
            SeedDefaultNotificationRuleLocked();
            QueueSave(SavePriority.Configuration);
            return CloneUser(admin);
        }
    }

    private void EnsureDefaultMaps(bool createStarterMap = false)
    {
        _document.Maps ??= [];

        if (_document.Maps.Count == 0 && createStarterMap)
        {
            _document.Maps.Add(BuildStarterMap());
        }

        EnsureMapPublicTokens();
        MigrateMapLayouts();
        EnsureStatusPageTokens();
    }


    /// <summary>The board a fresh install opens with. Deliberately a REAL board rather than two placeholder
    /// tiles: half the point of a wallboard editor is seeing what the widgets look like with something in
    /// them, and "add your first widget" teaches nobody what a gauge or an alert feed is for. It binds to
    /// whatever the seeded topology actually contains - an empty workspace still gets a valid board, just
    /// with unassigned tiles.</summary>
    private MonitoringMap BuildStarterMap()
    {
        var root = _document.RootProbe;
        // The demo loopback sensor first, by IDENTITY rather than by sorting on its name: a board whose
        // gauges and trends are all empty - because every seeded sensor points at a host this machine does
        // not have - teaches nothing.
        var sensors = MonitoringTopology.EnumerateDescendants(root).OfType<SensorElement>().ToList();
        if (_demoLoopbackSensorId is { } loopbackId)
        {
            var loopback = sensors.FirstOrDefault(candidate => candidate.Id == loopbackId);
            if (loopback is not null)
            {
                sensors.Remove(loopback);
                sensors.Insert(0, loopback);
            }
        }
        var containers = MonitoringTopology.EnumerateDescendants(root).OfType<MonitoringContainerElement>().ToList();
        Guid? sensor(int index) => index < sensors.Count ? sensors[index].Id : null;
        Guid? container(int index) => index < containers.Count ? containers[index].Id : root.Id;

        var order = 0;
        MonitoringMapTile tile(MonitoringMapTileKind kind, string title, int columnSpan, int rowSpan,
            Guid? elementId = null, Action<MonitoringMapTile>? configure = null)
        {
            var created = new MonitoringMapTile
            {
                Kind = kind,
                Title = title,
                ElementId = elementId,
                Order = order++,
                ColumnSpan = columnSpan,
                RowSpan = rowSpan
            };
            configure?.Invoke(created);
            // Through the same clamp the store and the editor use, so the seed cannot author a tile the
            // editor will silently resize the moment you open the board (the clock asked for one row, its
            // kind minimum is two, and opening the editor quietly changed the layout).
            MonitoringMapTileConstraints.Clamp(created, 12, 8);
            return created;
        }

        var overview = new MonitoringMapSlide
        {
            Name = "Overview",
            Title = "Operations",
            Subtitle = "Everything that must be up right now",
            Tiles =
            [
                // Same height as the clock beside it: a flow leaves a hole when one tile in a band is
                // shorter than its neighbour, and the starter board should not demonstrate that.
                tile(MonitoringMapTileKind.Heading, "Live status", 8, 2, configure: t => t.Text = "Every probe, every sensor"),
                tile(MonitoringMapTileKind.Clock, "Time", 4, 1),
                tile(MonitoringMapTileKind.Status, "Overall health", 4, 3, root.Id),
                tile(MonitoringMapTileKind.AlertFeed, "Open alerts", 8, 3, root.Id, t => t.ListLimit = 5),
                tile(MonitoringMapTileKind.Element, "Primary probe", 3, 2, container(0)),
                tile(MonitoringMapTileKind.Element, "Key sensor", 3, 2, sensor(0)),
                tile(MonitoringMapTileKind.Sla, "Uptime 7 days", 3, 2, sensor(0), t => t.SlaWindowDays = 7),
                tile(MonitoringMapTileKind.Value, "Latest reading", 3, 2, sensor(0))
            ]
        };

        order = 0;
        var detail = new MonitoringMapSlide
        {
            Name = "Detail",
            Title = "Trends",
            Subtitle = "How the numbers have been moving",
            Tiles =
            [
                tile(MonitoringMapTileKind.Graph, "Trend", 8, 4, sensor(0), t => t.GraphType = MonitoringMapTileGraphType.Area),
                tile(MonitoringMapTileKind.SensorList, "Worst first", 4, 4, root.Id, t =>
                {
                    t.ListMode = MonitoringMapListMode.Worst;
                    t.ListLimit = 6;
                }),
                tile(MonitoringMapTileKind.Value, "Gauge", 3, 3, sensor(0), t =>
                {
                    t.VisualType = MonitoringMapTileVisualType.Gauge;
                    t.GaugeMin = 0;
                    t.GaugeMax = 100;
                }),
                tile(MonitoringMapTileKind.Value, "Progress", 3, 3, sensor(1) ?? sensor(0), t =>
                {
                    t.VisualType = MonitoringMapTileVisualType.ProgressBar;
                    t.GaugeMin = 0;
                    t.GaugeMax = 100;
                }),
                tile(MonitoringMapTileKind.Element, "Second sensor", 3, 3, sensor(1)),
                tile(MonitoringMapTileKind.Text, "Notes", 3, 3, configure: t =>
                    t.Text = "Drag a widget to reorder it. Its width is in columns, its height in rows.")
            ]
        };

        return new MonitoringMap
        {
            Name = "Operations Wall",
            Description = "A starter board - edit it, or delete it once you have your own.",
            PublicToken = CreateToken(),
            LayoutVersion = MonitoringMap.CurrentLayoutVersion,
            Columns = 12,
            Rows = 8,
            Slides = [overview, detail]
        };
    }

    private void EnsureMapPublicTokens()
    {
        foreach (var map in _document.Maps)
        {
            if (string.IsNullOrWhiteSpace(map.PublicToken))
            {
                map.PublicToken = CreateToken();
                map.UpdatedUtc = DateTimeOffset.UtcNow;
            }
        }
    }

    /// <summary>Converts every map still on an older tile-geometry layout (v0 grid-cell or v1 free-px) onto
    /// the current v2 cell grid - see <see cref="MonitoringMapLayoutMigration"/>. Idempotent (an already-v2 map
    /// is a no-op), so it is safe to call from every map accessor (<see cref="EnsureDefaultMaps"/>) as well as
    /// once eagerly at startup and after a backup restore (<c>NormalizeAfterRestoreLocked</c>) which might
    /// reintroduce an older map.</summary>
    private void MigrateMapLayouts()
    {
        var changed = false;
        foreach (var map in _document.Maps)
        {
            if (map.LayoutVersion >= MonitoringMap.CurrentLayoutVersion)
            {
                continue;
            }

            MonitoringMapLayoutMigration.MigrateToCells(map);
            changed = true;
        }

        if (changed)
        {
            QueueSave(SavePriority.Configuration);
        }
    }

    private Guid? ResolveReceiverIdForRule(NotificationChannelKind channelKind, string recipient)
    {
        var kind = channelKind == NotificationChannelKind.Webhook
            ? NotificationEndpointKind.Webhook
            : NotificationEndpointKind.Email;

        var normalizedRecipient = recipient?.Trim() ?? string.Empty;

        var receiver = _document.NotificationReceivers.FirstOrDefault(candidate =>
            candidate.Kind == kind &&
            string.Equals(candidate.Target, normalizedRecipient, StringComparison.OrdinalIgnoreCase));

        if (receiver is not null)
        {
            return receiver.Id;
        }

        // No recipient to go by: leave the rule without a receiver (it says so when it fires) rather than guess one -
        // the guess used to fall back to ANY receiver, of any kind.
        if (string.IsNullOrWhiteSpace(normalizedRecipient))
        {
            return null;
        }

        receiver = new NotificationReceiver
        {
            Name = kind == NotificationEndpointKind.Webhook
                ? $"Webhook receiver ({normalizedRecipient})"
                : $"Email receiver ({normalizedRecipient})",
            Kind = kind,
            Target = normalizedRecipient
        };

        _document.NotificationReceivers.Add(receiver);
        return receiver.Id;
    }

    private void SynchronizeLegacyRuleFields(NotificationRule rule)
    {
        if (rule.SenderId is Guid senderId)
        {
            var sender = _document.NotificationSenders.FirstOrDefault(candidate => candidate.Id == senderId);
            if (sender is not null)
            {
                rule.ChannelKind = sender.Kind == NotificationEndpointKind.Webhook
                    ? NotificationChannelKind.Webhook
                    : NotificationChannelKind.Email;
            }
        }

        if (rule.ReceiverId is Guid receiverId)
        {
            var receiver = _document.NotificationReceivers.FirstOrDefault(candidate => candidate.Id == receiverId);
            if (receiver is not null)
            {
                rule.Recipient = receiver.Target;
            }
        }
    }

    private void EnsureDefaultAlertCollection()
    {
        lock (_gate)
        {
            _document.Alerts ??= [];
            _document.AlertMutes ??= [];
        }
    }

    /// <summary>
    /// Boot / restore invariant: before deleting an element closed its alerts, they stayed open for good - nothing ever
    /// reported on them again - and their links led to a sensor that was not there.
    /// </summary>
    private void CloseAlertsOfMissingElements()
    {
        lock (_gate)
        {
            EnsureDefaultAlertCollection();
            var existing = EnumerateElements(_document.RootProbe).Select(element => element.Id).ToHashSet();
            CloseAlertsOfRemovedElementsLocked(elementId => !existing.Contains(elementId), DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Under <c>_gate</c>: an element that was deleted can neither recover nor be acknowledged from its page, so its open
    /// alerts are closed (kept in the history with their own message) and its mutes dropped.
    /// </summary>
    private void CloseAlertsOfRemovedElementsLocked(Func<Guid, bool> isRemoved, DateTimeOffset now)
    {
        var changed = false;
        foreach (var alert in _document.Alerts.Where(alert => alert.IsActive && isRemoved(alert.ElementId)))
        {
            alert.ResolvedUtc = now;
            changed = true;
            AddEvent(new MonitoringEvent
            {
                TimestampUtc = now,
                Kind = MonitoringEventKind.AlertResolved,
                ElementId = alert.ElementId,
                ElementKind = alert.ElementKind,
                ElementName = alert.ElementName,
                ElementPath = alert.ElementPath,
                State = alert.State,
                Message = $"Closed - the {alert.ElementKind.ToString().ToLowerInvariant()} was deleted"
            });
        }

        if (_document.AlertMutes.RemoveAll(mute => isRemoved(mute.ElementId)) > 0)
        {
            changed = true;
        }

        if (changed)
        {
            QueueSave(SavePriority.Configuration);
        }
    }


    private void EnsureSensorDefinitionCatalog()
    {
        lock (_gate)
        {
            var builtIns = SensorDefinitionCatalog.BuiltIns;

            var merged = new List<SensorDefinition>(_document.SensorDefinitions.Count + builtIns.Count);
            var addedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var builtIn in builtIns)
            {
                merged.Add(CloneSensorDefinition(builtIn));
                addedKeys.Add(builtIn.Key);
            }

            // A retired type lingers in older workspaces and would still be offered in the create dropdown even
            // though no executor can run it. Keep it only while a sensor still references it, so nothing breaks
            // before that sensor has been migrated away.
            var typesInUse = MonitoringTopology.EnumerateSelfAndDescendants(_document.RootProbe)
                .OfType<SensorElement>()
                .Select(sensor => sensor.SensorTypeKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var definition in _document.SensorDefinitions)
            {
                if (addedKeys.Contains(definition.Key))
                {
                    continue;
                }

                if (SensorDefinitionCatalog.Retired.Contains(definition.Key) && !typesInUse.Contains(definition.Key))
                {
                    continue;
                }

                merged.Add(CloneSensorDefinition(definition));
            }

            _document.SensorDefinitions = merged;
            ApplyProgramAllowListLocked();
        }
    }

    private void EnsureSmallOfficeHomeLabTemplates()
    {
        var baseline = EnsureTemplate("small-office-baseline", "Small Office Baseline", MonitoringTemplateScope.Any);
        baseline.Settings.Enabled ??= true;
        SetDefaultPollingInterval(baseline.Settings, TimeSpan.FromMinutes(1));
        baseline.Settings.Timeout ??= TimeSpan.FromSeconds(5);
        baseline.Settings.RetryCount ??= 1;
        baseline.Settings.EventRetentionDays ??= 30;
        baseline.Settings.ObservationRetentionDays ??= 14;
        baseline.Settings.StatisticsRetentionDays ??= 365;
        baseline.Settings.StatisticsBucketMinutes ??= 60;
        SetDefaultParameter(baseline.Settings, "profile", "small-office-home-lab");

        var networkDevice = EnsureTemplate(
            "network-device-defaults",
            "Network Device Defaults",
            MonitoringTemplateScope.Host,
            parentTemplateId: baseline.Id);
        networkDevice.Settings.Enabled ??= true;
        SetDefaultPollingInterval(networkDevice.Settings, TimeSpan.FromMinutes(1));
        networkDevice.Settings.Timeout ??= TimeSpan.FromSeconds(5);
        SetDefaultParameter(networkDevice.Settings, "snmp.community", "public");
        SetDefaultParameter(networkDevice.Settings, "snmp.version", "v2c");
        SetDefaultParameter(networkDevice.Settings, "snmp.port", "161");

        var windowsHost = EnsureTemplate(
            "windows-host-defaults",
            "Windows Host Defaults",
            MonitoringTemplateScope.Host,
            parentTemplateId: baseline.Id);
        windowsHost.Settings.Enabled ??= true;
        SetDefaultPollingInterval(windowsHost.Settings, TimeSpan.FromMinutes(1));
        windowsHost.Settings.Timeout ??= TimeSpan.FromSeconds(10);
        SetDefaultParameter(windowsHost.Settings, "winrm.port", "5985");
        SetDefaultParameter(windowsHost.Settings, "winrm.useSsl", "false");
        SetDefaultParameter(windowsHost.Settings, "winrm.configurationName", "Microsoft.PowerShell");

    }

    private MonitoringTemplate EnsureTemplate(
        string templateKey,
        string templateName,
        MonitoringTemplateScope targetKind,
        string? sensorTypeKey = null,
        Guid? parentTemplateId = null)
    {
        var template = _document.Templates.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, templateKey, StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(candidate.Key) &&
             string.Equals(candidate.Name, templateName, StringComparison.OrdinalIgnoreCase) &&
             candidate.TargetKind == targetKind));

        if (template is null)
        {
            template = new MonitoringTemplate
            {
                Key = templateKey,
                Name = templateName,
                TargetKind = targetKind,
                SensorTypeKey = sensorTypeKey,
                ParentTemplateId = parentTemplateId
            };
            _document.Templates.Add(template);
            return template;
        }

        if (string.IsNullOrWhiteSpace(template.Key))
        {
            template.Key = templateKey;
        }

        if (string.IsNullOrWhiteSpace(template.Name))
        {
            template.Name = templateName;
        }

        if (template.TargetKind == MonitoringTemplateScope.Any)
        {
            template.TargetKind = targetKind;
        }

        if (string.IsNullOrWhiteSpace(template.SensorTypeKey) && !string.IsNullOrWhiteSpace(sensorTypeKey))
        {
            template.SensorTypeKey = sensorTypeKey;
        }

        if (template.ParentTemplateId is null && parentTemplateId.HasValue)
        {
            template.ParentTemplateId = parentTemplateId;
        }

        return template;
    }

    private static void SetDefaultParameter(MonitoringSettings settings, string key, string value)
    {
        if (!settings.Parameters.TryGetValue(key, out var currentValue) || string.IsNullOrWhiteSpace(currentValue))
        {
            settings.Parameters[key] = value;
        }
    }

    private static void SetDefaultPollingInterval(MonitoringSettings settings, TimeSpan interval)
    {
        if (settings.PollingInterval is null && settings.PollingSchedule is null)
        {
            settings.PollingInterval = interval;
        }
    }

    private static void SetDefaultDailySchedule(MonitoringSettings settings, TimeSpan timeOfDay)
    {
        if (settings.PollingInterval is null && settings.PollingSchedule is null)
        {
            settings.PollingSchedule = new MonitoringSchedule
            {
                Mode = MonitoringScheduleMode.Daily,
                TimeOfDay = timeOfDay
            };
        }
    }

    private static void SetDefaultChannelThreshold(
        MonitoringSettings settings,
        string channelKey,
        string severity,
        ThresholdRule rule)
    {
        var key = MonitoringSettings.BuildChannelThresholdKey(channelKey, severity);
        if (!settings.Thresholds.ContainsKey(key))
        {
            MonitoringSettings.SetChannelThreshold(settings, channelKey, severity, rule);
        }
    }

    private static void SetDefaultOrMigrateChannelThreshold(
        MonitoringSettings settings,
        string channelKey,
        string severity,
        ThresholdRule rule,
        params string[] migrateFrom)
    {
        _ = migrateFrom;
        var key = MonitoringSettings.BuildChannelThresholdKey(channelKey, severity);
        if (!settings.Thresholds.ContainsKey(key))
        {
            MonitoringSettings.SetChannelThreshold(settings, channelKey, severity, rule);
        }
    }

    private const string DemoLoopbackSensorName = "Loopback latency";

    /// <summary>Set by <see cref="EnsureDemoLoopbackSensor"/> so <see cref="BuildStarterMap"/> can bind to it
    /// directly. Looking it up again by name is the kind of indirection that quietly stops matching.</summary>
    private Guid? _demoLoopbackSensorId;

    /// <summary>One demo sensor that actually REPORTS. The other demo sensors point at hosts a dev box does
    /// not have, so every widget on the starter board showed an error and the gauges and bars - which refuse
    /// to draw a dial without a reading - rendered as empty cards. A ping to loopback always answers, so the
    /// example board demonstrates the widgets instead of demonstrating failure states.</summary>
    private void EnsureDemoLoopbackSensor()
    {
        const string sensorTarget = "127.0.0.1";
        const string sensorName = DemoLoopbackSensorName;

        var sensor = EnumerateElements(_document.RootProbe)
            .OfType<SensorElement>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.SensorTypeKey, PingSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Name, sensorName, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement(sensorName, PingSensorExecutor.Definition.Key, sensorTarget)
            {
                Description = "Always-on demo sensor so the example board has live numbers in it"
            };
            AddChild(_document.RootProbe, sensor);
        }

        _demoLoopbackSensorId = sensor.Id;
    }

    private void EnsureDefaultWindowsHealthSensor()
    {
        const string sensorName = "Windows Health";
        const string sensorTarget = "windows-host";
        const string templateKey = "windows-health";

        var template = _document.Templates.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, templateKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.Name, sensorName, StringComparison.OrdinalIgnoreCase));

        var sensor = EnumerateElements(_document.RootProbe)
            .OfType<SensorElement>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.SensorTypeKey, PowerShellRemoteSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Name, sensorName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Target, sensorTarget, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement(sensorName, PowerShellRemoteSensorExecutor.Definition.Key, sensorTarget)
            {
                Description = "Windows workstation health monitor"
            };
            AddChild(_document.RootProbe, sensor);
        }

        sensor.ParentId = _document.RootProbe.Id;
        sensor.SensorTypeKey = PowerShellRemoteSensorExecutor.Definition.Key;
        sensor.Target = sensorTarget;

        if (template is not null)
        {
            ApplyTemplateOriginCopy(sensor, template);
        }

        sensor.Settings.Highlight = true;
    }

    private void EnsureUnifiCloudSensor()
    {
        var apiKey = _runtimeOptions.UnifiCloudApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        const string sensorName = "UniFi Cloud";

        var sensor = EnumerateElements(_document.RootProbe)
            .OfType<SensorElement>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.SensorTypeKey, UnifiHealthSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Name, sensorName, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement(sensorName, UnifiHealthSensorExecutor.Definition.Key, string.Empty)
            {
                Description = "UniFi Site Manager cloud health (auto-provisioned from Matmon__UnifiCloudApiKey)"
            };
            AddChild(_document.RootProbe, sensor);
        }

        sensor.ParentId = _document.RootProbe.Id;
        sensor.Settings.Parameters["unifi.mode"] = "cloud";
        sensor.Settings.Parameters["unifi.apiKey"] = apiKey;
    }

    /// <summary>The legacy scope-based <c>proxmox</c> sensor type was retired (split into <c>proxmox-health</c>
    /// + <c>proxmox-node-health</c>), so a workspace that still holds one fails with "No executor is registered
    /// for sensor type 'proxmox'". Rewrite any leftover <c>proxmox</c> sensor/template to the right replacement -
    /// <c>pve.scope=cluster</c> → cluster health, otherwise the per-node type. Idempotent (no-op once migrated).</summary>
    private void MigrateRetiredProxmoxSensors()
    {
        const string legacyKey = "proxmox";

        static string Replacement(MonitoringSettings settings) =>
            settings.Parameters.TryGetValue("pve.scope", out var scope) && string.Equals(scope, "cluster", StringComparison.OrdinalIgnoreCase)
                ? ProxmoxHealthSensorExecutor.Definition.Key
                : ProxmoxNodeHealthSensorExecutor.Definition.Key;

        var changed = false;

        foreach (var sensor in EnumerateElements(_document.RootProbe).OfType<SensorElement>()
            .Where(candidate => string.Equals(candidate.SensorTypeKey, legacyKey, StringComparison.OrdinalIgnoreCase)))
        {
            sensor.SensorTypeKey = Replacement(sensor.Settings);
            changed = true;
        }

        foreach (var template in _document.Templates
            .Where(candidate => string.Equals(candidate.SensorTypeKey, legacyKey, StringComparison.OrdinalIgnoreCase)))
        {
            template.SensorTypeKey = Replacement(template.Settings);
            changed = true;
        }

        if (changed)
        {
            QueueSave(SavePriority.Configuration);
        }
    }

    private void EnsureDefaultProxmoxSensor()
    {
        const string sensorName = "PVE";
        const string sensorTarget = "proxmox-host";
        const string templateKey = "proxmox-pve-node";

        var template = _document.Templates.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, templateKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.Name, "Proxmox PVE Node", StringComparison.OrdinalIgnoreCase));

        var sensor = EnumerateElements(_document.RootProbe)
            .OfType<SensorElement>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.SensorTypeKey, ProxmoxNodeHealthSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Name, sensorName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Target, sensorTarget, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement(sensorName, ProxmoxNodeHealthSensorExecutor.Definition.Key, sensorTarget)
            {
                Description = "Proxmox node health monitor"
            };
            AddChild(_document.RootProbe, sensor);
        }

        sensor.ParentId = _document.RootProbe.Id;
        sensor.SensorTypeKey = ProxmoxNodeHealthSensorExecutor.Definition.Key;
        sensor.Target = sensorTarget;

        if (template is not null)
        {
            ApplyTemplateOriginCopy(sensor, template);
        }

        if (sensor.Settings.Parameters.TryGetValue("payloadSize", out var legacyScope) &&
            !sensor.Settings.Parameters.ContainsKey("pve.scope"))
        {
            sensor.Settings.Parameters["pve.scope"] = string.Equals(legacyScope, "node", StringComparison.OrdinalIgnoreCase)
                ? "node"
                : "node";
            sensor.Settings.Parameters.Remove("payloadSize");
        }
        else
        {
            sensor.Settings.Parameters["pve.scope"] = "node";
            sensor.Settings.Parameters.Remove("payloadSize");
        }

        // Last-resort defaults: these run after the template copy on purpose, so a template that carries its
        // own API user/token keeps them instead of being overwritten with the demo values.
        if (!sensor.Settings.Parameters.ContainsKey("pve.user"))
        {
            sensor.Settings.Parameters["pve.user"] = "root@pam";
        }

        if (!sensor.Settings.Parameters.ContainsKey("pve.tokenId"))
        {
            sensor.Settings.Parameters["pve.tokenId"] = "monitoring";
        }

        sensor.Settings.Highlight = true;
    }

    private void EnsureProbeMetadataRecursive(ProbeElement probe, bool isRoot = false)
    {
        if (string.IsNullOrWhiteSpace(probe.ProbeId))
        {
            probe.ProbeId = isRoot
                ? "master"
                : GenerateUniqueProbeId(probe.Name);
        }

        if (string.IsNullOrWhiteSpace(probe.EnrollmentToken) && !isRoot)
        {
            probe.EnrollmentToken = CreateToken();
        }

        foreach (var childProbe in probe.Children.OfType<ProbeElement>())
        {
            EnsureProbeMetadataRecursive(childProbe);
        }
    }

    private void EnsureProbeHeartbeatSensorsRecursive(ProbeElement probe, bool isRoot = false)
    {
        if (!isRoot)
        {
            EnsureProbeHeartbeatSensor(probe);
        }

        foreach (var childProbe in probe.Children.OfType<ProbeElement>())
        {
            EnsureProbeHeartbeatSensorsRecursive(childProbe);
        }
    }

    private void EnsureProbeHealthSensorsRecursive(ProbeElement probe)
    {
        EnsureProbeHealthSensor(probe);

        foreach (var childProbe in probe.Children.OfType<ProbeElement>())
        {
            EnsureProbeHealthSensorsRecursive(childProbe);
        }
    }

    private void EnsureProbeHeartbeatSensor(ProbeElement probe)
    {
        var sensor = probe.Children
            .OfType<SensorElement>()
            .FirstOrDefault(candidate => string.Equals(candidate.SensorTypeKey, ProbeHeartbeatSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement("Heartbeat", ProbeHeartbeatSensorExecutor.Definition.Key, probe.ProbeId)
            {
                Description = "Probe heartbeat monitor"
            };
            AddChild(probe, sensor);
        }
        else
        {
            sensor.ParentId = probe.Id;
            sensor.Target = probe.ProbeId;
            if (string.IsNullOrWhiteSpace(sensor.Name))
            {
                sensor.Name = "Heartbeat";
            }
        }

        ApplyParameterDefaults(sensor.Settings, ProbeHeartbeatSensorExecutor.Definition);
        // Never tighter than an agent's own 30 s beat - an agent keeps that cadence whatever the primary is set to.
        EnsureHeartbeatThresholdDefaults(sensor.Settings, Math.Max(_runtimeOptions.HeartbeatIntervalSeconds, 30));
    }

    private static void EnsureProbeHealthSensor(ProbeElement probe)
    {
        var sensor = probe.Children
            .OfType<SensorElement>()
            .FirstOrDefault(candidate => string.Equals(candidate.SensorTypeKey, ProbeHealthSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase));

        if (sensor is null)
        {
            sensor = new SensorElement("Probe Health", ProbeHealthSensorExecutor.Definition.Key, probe.ProbeId)
            {
                Description = "Probe connection and storage health"
            };
            AddChild(probe, sensor);
        }
        else
        {
            sensor.ParentId = probe.Id;
            sensor.Target = probe.ProbeId;
            if (string.IsNullOrWhiteSpace(sensor.Name))
            {
                sensor.Name = "Probe Health";
            }
        }

        sensor.Settings.Enabled ??= true;
        sensor.Settings.PollingInterval ??= TimeSpan.FromSeconds(30);
        sensor.Settings.Timeout ??= TimeSpan.FromSeconds(5);
        sensor.Settings.DefaultChannelKey ??= "storageFreePercent";
        ApplyParameterDefaults(sensor.Settings, ProbeHealthSensorExecutor.Definition);
        EnsureProbeHealthThresholdDefaults(sensor.Settings);
    }

    // The heartbeat's limits follow the beat it judges: warning after ~2 missed beats, critical after ~4 (+10 s for the
    // request itself). They used to be a flat 30 / 60 s - at the default 30 s beat the warning sat ON the beat period, so
    // latency alone tripped it, and a primary set to 60 s had every heartbeat sensor flapping. A sensor still carrying
    // exactly the old flat defaults gets the new ones; a value an admin chose is left alone.
    private static void EnsureHeartbeatThresholdDefaults(MonitoringSettings settings, int heartbeatIntervalSeconds)
    {
        var interval = Math.Clamp(heartbeatIntervalSeconds, 5, 300);
        var warningKey = MonitoringSettings.BuildChannelThresholdKey("ageSeconds", "warning");
        var criticalKey = MonitoringSettings.BuildChannelThresholdKey("ageSeconds", "critical");
        settings.Thresholds.TryGetValue(warningKey, out var warning);
        settings.Thresholds.TryGetValue(criticalKey, out var critical);
        if (!IsDefaultHeartbeatPair(warning, critical))
        {
            return; // an admin's own limits
        }

        settings.Thresholds[warningKey] = MonitoringSettings.FormatThresholdRule(new ThresholdRule(ThresholdDirection.Above, interval * 2 + 10));
        settings.Thresholds[criticalKey] = MonitoringSettings.FormatThresholdRule(new ThresholdRule(ThresholdDirection.Above, interval * 4 + 10));
    }

    // Missing, the old flat 30 / 60, or a pair this method derived for some interval (so a changed interval moves them).
    private static bool IsDefaultHeartbeatPair(string? warning, string? critical)
    {
        static double? Above(string? rule) =>
            MonitoringSettings.TryParseThresholdRule(rule, out var parsed) && parsed.Direction == ThresholdDirection.Above
                ? parsed.Value
                : null;

        if (warning is null && critical is null)
        {
            return true;
        }

        var w = Above(warning);
        var c = Above(critical);
        return (w, c) is (30, 60) || (w is { } derivedWarning && c is { } derivedCritical && derivedWarning > 10 && derivedCritical - 10 == 2 * (derivedWarning - 10));
    }

    private static void EnsureProbeHealthThresholdDefaults(MonitoringSettings settings)
    {
        SetDefaultChannelThreshold(settings, "storageFreePercent", "warning", new ThresholdRule(ThresholdDirection.Below, 15));
        SetDefaultChannelThreshold(settings, "storageFreePercent", "critical", new ThresholdRule(ThresholdDirection.Below, 8));
        SetDefaultChannelThreshold(settings, "connected", "critical", new ThresholdRule(ThresholdDirection.Below, 0.5));
        SetDefaultChannelThreshold(settings, "dataPathAvailable", "critical", new ThresholdRule(ThresholdDirection.Below, 0.5));
    }

    private static void ApplyParameterDefaults(MonitoringSettings settings, SensorDefinition definition)
    {
        foreach (var parameter in definition.Parameters)
        {
            if (parameter.DefaultValue is null)
            {
                continue;
            }

            if (!settings.Parameters.ContainsKey(parameter.Key))
            {
                settings.Parameters[parameter.Key] = parameter.DefaultValue;
            }
        }
    }

    private MonitoringContainerElement ResolveParentContainer(Guid? parentId, params MonitoringElementKind[] allowedKinds)
    {
        var parent = parentId is Guid id
            ? FindElement(id)
            : _document.RootProbe;

        if (parent is null)
        {
            throw new InvalidOperationException("Parent element was not found.");
        }

        if (parent is not MonitoringContainerElement container)
        {
            throw new InvalidOperationException("Selected parent cannot contain children.");
        }

        if (allowedKinds.Length > 0 && !allowedKinds.Contains(parent.Kind))
        {
            throw new InvalidOperationException($"Parent kind '{parent.Kind}' is not allowed here.");
        }

        return container;
    }

    private static MonitoringElementKind[] GetAllowedParentKinds(MonitoringElement element)
    {
        return element switch
        {
            ProbeElement => [MonitoringElementKind.Probe],
            FolderElement => [MonitoringElementKind.Probe, MonitoringElementKind.Folder],
            HostElement => [MonitoringElementKind.Probe, MonitoringElementKind.Folder],
            SensorElement => [MonitoringElementKind.Probe, MonitoringElementKind.Folder, MonitoringElementKind.Host],
            _ => []
        };
    }

    private static MonitoringContainerElement? FindParentContainer(MonitoringContainerElement parent, Guid childId)
    {
        if (parent.Children.Any(candidate => candidate.Id == childId))
        {
            return parent;
        }

        foreach (var childContainer in parent.Children.OfType<MonitoringContainerElement>())
        {
            var found = FindParentContainer(childContainer, childId);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static void AddChild(MonitoringContainerElement parent, MonitoringElement child)
    {
        child.ParentId = parent.Id;
        parent.Children.Add(child);
    }

    private static bool RemoveChild(MonitoringContainerElement parent, Guid id)
    {
        var child = parent.Children.FirstOrDefault(candidate => candidate.Id == id);
        if (child is not null)
        {
            parent.Children.Remove(child);
            return true;
        }

        foreach (var childContainer in parent.Children.OfType<MonitoringContainerElement>())
        {
            if (RemoveChild(childContainer, id))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// One-time migration from the old live template-inheritance model to copy + origin: bake each
    /// element's applied templates' values into its own settings (the element's own values win),
    /// record the last applied template as the origin, and clear the legacy link list.
    /// </summary>
    private void MigrateAppliedTemplatesToCopies()
    {
        var elements = EnumerateElements(_document.RootProbe)
            .Where(element => element.AppliedTemplateIds.Count > 0)
            .ToList();

        if (elements.Count == 0)
        {
            return;
        }

        var templateMap = _document.Templates.ToDictionary(template => template.Id);
        var resolver = new MonitoringInheritanceResolver();

        foreach (var element in elements)
        {
            var baked = new MonitoringSettings();
            var origin = element.TemplateOriginId;

            foreach (var templateId in element.AppliedTemplateIds)
            {
                if (templateMap.TryGetValue(templateId, out var template))
                {
                    baked.ApplyFrom(resolver.ResolveTemplate(template, templateMap));
                    origin = templateId;
                }
            }

            baked.ApplyFrom(element.Settings);
            element.Settings = baked;
            element.TemplateOriginId = origin;
            element.AppliedTemplateIds.Clear();
        }

        QueueSave(SavePriority.Configuration);
    }

    /// <summary>
    /// Links a provisioned element to a template the copy + origin way: the template's resolved values are
    /// baked into the element's own settings (the element's own values win) and the template is recorded as
    /// the origin. Invariant: a persisted element carries <see cref="MonitoringElement.TemplateOriginId"/>
    /// only - the legacy AppliedTemplateIds list must stay empty, because the provisioners run AFTER
    /// <see cref="MigrateAppliedTemplatesToCopies"/> and would otherwise re-add on every boot a link the
    /// migration has already baked in.
    /// </summary>
    private void ApplyTemplateOriginCopy(MonitoringElement element, MonitoringTemplate template)
    {
        var templateMap = _document.Templates.ToDictionary(candidate => candidate.Id);
        var baked = new MonitoringInheritanceResolver().ResolveTemplate(template, templateMap);
        baked.ApplyFrom(element.Settings);
        element.Settings = baked;
        element.TemplateOriginId = template.Id;
    }

    /// <summary>
    /// One-time migration of SSL certificate sensors from the legacy ssl.warningDays /
    /// ssl.criticalDays parameters to real remainingDays channel thresholds (carrying any custom
    /// values over), so expiry warning/critical is configured like every other sensor's thresholds.
    /// </summary>
    private void MigrateSslCertificateThresholds()
    {
        var sslSensors = EnumerateElements(_document.RootProbe)
            .OfType<SensorElement>()
            .Where(sensor => string.Equals(sensor.SensorTypeKey, SslCertificateSensorExecutor.Definition.Key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (sslSensors.Count == 0)
        {
            return;
        }

        var changed = false;
        foreach (var sensor in sslSensors)
        {
            var hadParams = sensor.Settings.Parameters.ContainsKey("ssl.warningDays")
                || sensor.Settings.Parameters.ContainsKey("ssl.criticalDays");
            var hadWarning = MonitoringSettings.TryReadChannelThreshold(
                sensor.Settings, SslCertificateSensorExecutor.RemainingDaysChannelKey, "warning", out _);

            SslCertificateSensorExecutor.EnsureDefaultThresholds(sensor.Settings);

            if (hadParams || !hadWarning)
            {
                changed = true;
            }
        }

        if (changed)
        {
            QueueSave(SavePriority.Configuration);
        }
    }

    // Thin delegator kept because ~29 call sites across the store partials use the short name.
    private static IEnumerable<MonitoringElement> EnumerateElements(MonitoringElement element) =>
        MonitoringTopology.EnumerateSelfAndDescendants(element);

    private string GenerateUniqueProbeId(string name)
    {
        var baseId = Slugify(name);
        if (string.IsNullOrWhiteSpace(baseId))
        {
            baseId = "probe";
        }

        var existing = EnumerateElements(_document.RootProbe)
            .OfType<ProbeElement>()
            .Select(probe => probe.ProbeId)
            .Concat(EnumerateElements(_document.RootProbe).OfType<HostElement>().Select(host => host.Agent?.ProbeId ?? string.Empty))
            .Concat((_document.PendingAgents ??= []).Select(pending => pending.ProbeId))
            .Where(probeId => !string.IsNullOrWhiteSpace(probeId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidate = baseId;
        var suffix = 2;
        while (existing.Contains(candidate))
        {
            candidate = $"{baseId}-{suffix++}";
        }

        return candidate;
    }

    private static string Slugify(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var lastWasDash = false;

        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                lastWasDash = false;
                continue;
            }

            if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        return builder.ToString().Trim('-');
    }

    private static string CreateToken()
    {
        Span<byte> buffer = stackalloc byte[16];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToHexString(buffer).ToLowerInvariant();
    }


    private string GetElementName(Guid elementId)
    {
        return FindElementInternal(elementId)?.Name ?? elementId.ToString("N");
    }

    private string GetElementPath(Guid elementId)
    {
        var element = FindElementInternal(elementId);
        return element is null ? elementId.ToString("N") : GetElementPath(element);
    }

    private string GetElementPath(MonitoringElement element)
    {
        var lineage = BuildLineage(element);
        return string.Join(" / ", lineage.Select(node => node.Name));
    }

    private IReadOnlyList<MonitoringElement> BuildLineage(MonitoringElement element)
    {
        var lineage = new List<MonitoringElement>();
        var current = element;

        while (true)
        {
            lineage.Add(current);

            if (current.ParentId is not Guid parentId)
            {
                break;
            }

            var parent = FindElementInternal(parentId);
            if (parent is null)
            {
                break;
            }

            current = parent;
        }

        lineage.Reverse();
        return lineage;
    }

    private MonitoringElement? FindElementInternal(Guid id)
    {
        return EnumerateElements(_document.RootProbe).FirstOrDefault(element => element.Id == id);
    }

    private static string BuildStateChangeMessage(SensorState? previousState, SensorState currentState, string? message)
    {
        var transition = previousState is null
            ? $"state {MonitoringStatePresentation.Label(currentState)}"
            : $"{MonitoringStatePresentation.Label(previousState.Value)} -> {MonitoringStatePresentation.Label(currentState)}";

        if (string.IsNullOrWhiteSpace(message))
        {
            return transition;
        }

        return $"{transition}: {message}";
    }

    private static string AppendExecutionProbe(string message, string? probeName, string? probeId)
    {
        if (string.IsNullOrWhiteSpace(probeName) && string.IsNullOrWhiteSpace(probeId))
        {
            return message;
        }

        var probe = string.IsNullOrWhiteSpace(probeName)
            ? probeId!.Trim()
            : string.IsNullOrWhiteSpace(probeId)
                ? probeName.Trim()
                : $"{probeName.Trim()} ({probeId.Trim()})";
        return $"{message} via {probe}";
    }

    private void ResolveAlertsForElement(Guid elementId, DateTimeOffset resolvedAt, string message)
    {
        foreach (var alert in _document.Alerts.Where(alert => alert.IsActive && alert.ElementId == elementId))
        {
            alert.ResolvedUtc = resolvedAt;
            if (!string.IsNullOrWhiteSpace(message))
            {
                alert.Message = message;
            }

            AddEvent(new MonitoringEvent
            {
                TimestampUtc = resolvedAt,
                Kind = MonitoringEventKind.AlertResolved,
                ElementId = alert.ElementId,
                ElementKind = alert.ElementKind,
                ElementName = alert.ElementName,
                ElementPath = alert.ElementPath,
                State = alert.State,
                Message = alert.Message
            });
        }
    }

    /// <summary>
    /// Alerta-style recovery: when a sensor returns to a healthy state, an alert that
    /// the operator already acknowledged is resolved (worked off + condition cleared),
    /// but an unacknowledged alert is only flagged recovered and stays active so it
    /// remains visible until someone acknowledges it.
    /// </summary>
    /// <summary>Returns true when it made a persist-worthy change to <c>_document.Alerts</c> (so the caller only
    /// re-saves workspace.json when something actually changed - a healthy poll of a sensor with no active alert
    /// changes nothing and must not churn the file).</summary>
    public bool TryMarkAlertEscalated(Guid alertId, Guid ruleId, int step, DateTimeOffset now)
    {
        lock (_gate)
        {
            var alert = _document.Alerts.FirstOrDefault(candidate => candidate.Id == alertId);
            if (alert is null || alert.Escalations.Any(mark => mark.RuleId == ruleId && mark.Step == step))
            {
                return false;
            }

            alert.Escalations.Add(new AlertEscalationMark { RuleId = ruleId, Step = step, SentUtc = now });
            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    /// <summary>True while a sensor with an alert delay has been in trouble for less than that delay (or its streak is not
    /// known yet - the poll path records it). Must hold <c>_gate</c>.</summary>
    private bool IsAlertDelayPendingLocked(SensorElement sensor, DateTimeOffset now)
    {
        var delaySeconds = _telemetryInheritanceResolver.Resolve(BuildLineage(sensor), _document.Templates.ToDictionary(template => template.Id)).AlertDelaySeconds;
        if (delaySeconds is not > 0)
        {
            return false;
        }

        return !_problemSince.TryGetValue(sensor.Id, out var since) || now - since < TimeSpan.FromSeconds(delaySeconds.Value);
    }

    private bool MarkAlertsRecoveredForElement(Guid elementId, DateTimeOffset recoveredAt)
    {
        var changed = false;
        foreach (var alert in _document.Alerts.Where(alert => alert.IsActive && alert.ElementId == elementId))
        {
            if (alert.IsAcknowledged)
            {
                alert.RecoveredUtc ??= recoveredAt;
                alert.ResolvedUtc = recoveredAt;
                changed = true;
                AddEvent(new MonitoringEvent
                {
                    TimestampUtc = recoveredAt,
                    Kind = MonitoringEventKind.AlertResolved,
                    ElementId = alert.ElementId,
                    ElementKind = alert.ElementKind,
                    ElementName = alert.ElementName,
                    ElementPath = alert.ElementPath,
                    State = alert.State,
                    Message = alert.Message
                });
                _notificationSink?.Enqueue(new AlertNotificationEvent(
                    alert.Id, alert.ElementId, SensorState.Healthy, "Condition cleared", recoveredAt, NotificationTransition.Recovered));
            }
            else if (alert.RecoveredUtc is null)
            {
                // Condition cleared but nobody has acknowledged it yet - keep it open.
                alert.RecoveredUtc = recoveredAt;
                changed = true;
                AddEvent(new MonitoringEvent
                {
                    TimestampUtc = recoveredAt,
                    Kind = MonitoringEventKind.AlertRecovered,
                    ElementId = alert.ElementId,
                    ElementKind = alert.ElementKind,
                    ElementName = alert.ElementName,
                    ElementPath = alert.ElementPath,
                    State = SensorState.Healthy,
                    Message = "Condition cleared - the alert stays open until it is acknowledged"
                });
                _notificationSink?.Enqueue(new AlertNotificationEvent(
                    alert.Id, alert.ElementId, SensorState.Healthy, "Condition cleared", recoveredAt, NotificationTransition.Recovered));
            }
        }
        return changed;
    }

    /// <summary>Returns true when it made a persist-worthy change to <c>_document.Alerts</c>. A re-confirmed active
    /// alert whose only change is <c>LastSeenUtc</c> (same state + message + identity) returns FALSE: the timestamp
    /// is decorative (recomputed on the next poll) so it must not force a workspace.json rewrite every poll. The
    /// caller (<c>RecordSensorObservation</c>) only saves when this is true.</summary>
    private bool SyncSensorAlertFromObservation(
        Guid sensorId,
        SensorExecutionResult result,
        DateTimeOffset timestampUtc)
    {
        if (result.State is not (SensorState.Warning or SensorState.Critical))
        {
            _problemSince.Remove(sensorId);
            return MarkAlertsRecoveredForElement(sensorId, timestampUtc);
        }

        if (!_problemSince.ContainsKey(sensorId))
        {
            _problemSince[sensorId] = timestampUtc;
        }

        // Muted element: the operator worked it off and asked not to be re-alarmed - don't raise/re-open
        // (and so fire no notification) until the mute lifts. Mute already cleared any active episode.
        if (IsElementMutedLocked(sensorId, timestampUtc))
        {
            return false;
        }

        var sensor = FindElementInternal(sensorId) as SensorElement;
        if (sensor is null)
        {
            return false;
        }

        var path = GetElementPath(sensor);
        var message = string.IsNullOrWhiteSpace(result.Message)
            ? MonitoringStatePresentation.Label(result.State)
            : result.Message;
        var existing = _document.Alerts.FirstOrDefault(alert => alert.IsActive && alert.ElementId == sensorId);
        if (existing is null && IsAlertDelayPendingLocked(sensor, timestampUtc))
        {
            return false; // the problem has not lasted long enough yet - the sensor shows it, the alert waits
        }

        if (existing is null && ActiveMaintenanceLocked(sensorId, timestampUtc) is not null)
        {
            return false; // a maintenance window covers it: no new alert until it is over (the next check after it raises one)
        }

        if (existing is null && IsDependencyCheckPendingLocked(sensor, timestampUtc))
        {
            return false; // its dependency has not been checked since the problem began - it might be the router that is down
        }

        if (existing is null)
        {
            var raised = new MonitoringAlert
            {
                ElementId = sensor.Id,
                ElementKind = sensor.Kind,
                ElementName = sensor.Name,
                ElementPath = path,
                State = result.State,
                Message = message,
                FirstSeenUtc = timestampUtc,
                LastSeenUtc = timestampUtc
            };
            _document.Alerts.Add(raised);

            AddEvent(new MonitoringEvent
            {
                TimestampUtc = timestampUtc,
                Kind = MonitoringEventKind.AlertRaised,
                ElementId = sensor.Id,
                ElementKind = sensor.Kind,
                ElementName = sensor.Name,
                ElementPath = path,
                State = result.State,
                Message = message
            });

            // Hand the raised alert to the notification dispatcher (non-blocking enqueue). Matching,
            // rendering and SMTP delivery happen off this hot path in NotificationDispatchService.
            _notificationSink?.Enqueue(new AlertNotificationEvent(
                raised.Id, raised.ElementId, raised.State, message, timestampUtc, NotificationTransition.Raised));
            return true; // a new alert is persist-worthy
        }

        // Material change = anything the persisted alert should reflect (state / message / identity / a re-alarm).
        // A pure LastSeenUtc touch is NOT material - it must not re-save workspace.json every poll.
        var reAlarm = existing.RecoveredUtc is not null;
        var material = reAlarm
            || existing.State != result.State
            || !string.Equals(existing.Message, message, StringComparison.Ordinal)
            || existing.ElementKind != sensor.Kind
            || !string.Equals(existing.ElementName, sensor.Name, StringComparison.Ordinal)
            || !string.Equals(existing.ElementPath, path, StringComparison.Ordinal);

        existing.ElementKind = sensor.Kind;
        existing.ElementName = sensor.Name;
        existing.ElementPath = path;
        existing.State = result.State;
        existing.Message = message;
        existing.LastSeenUtc = timestampUtc;

        // Re-alarm transition: the alert had cleared (RecoveredUtc set) and is now firing again. Re-open the
        // episode and notify - otherwise the re-fire is silent AND, because the notification episode stays
        // closed, the *next* recovery is dropped too. The dispatcher applies the per-rule cooldown, so a
        // flapping sensor still can't spam. (No enqueue while it stays continuously active - only on the flip.)
        if (reAlarm)
        {
            existing.RecoveredUtc = null;
            AddEvent(new MonitoringEvent
            {
                TimestampUtc = timestampUtc,
                Kind = MonitoringEventKind.AlertReopened,
                ElementId = sensor.Id,
                ElementKind = sensor.Kind,
                ElementName = sensor.Name,
                ElementPath = path,
                State = result.State,
                Message = message
            });
            _notificationSink?.Enqueue(new AlertNotificationEvent(
                existing.Id, existing.ElementId, result.State, message, timestampUtc, NotificationTransition.Raised));
        }

        return material;
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false
        };

        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static SensorDefinition CloneSensorDefinition(SensorDefinition source)
    {
        return new SensorDefinition
        {
            Key = source.Key,
            DisplayName = source.DisplayName,
            Description = source.Description,
            UsageLevel = source.UsageLevel ?? SensorUsageCatalog.Resolve(source.Key),
            ChannelMode = source.ChannelMode,
            Parameters = source.Parameters.Select(parameter => new SensorParameterDefinition
            {
                Key = parameter.Key,
                Label = parameter.Label,
                Group = parameter.Group,
                Kind = parameter.Kind,
                Description = parameter.Description,
                Required = parameter.Required,
                DefaultValue = parameter.DefaultValue,
                Placeholder = parameter.Placeholder,
                Min = parameter.Min,
                Max = parameter.Max,
                Step = parameter.Step,
                CredentialKind = parameter.CredentialKind,
                VisibleWhenParameterKey = parameter.VisibleWhenParameterKey,
                VisibleWhenValues = parameter.VisibleWhenValues.ToArray(),
                Options = parameter.Options.Select(option => new SensorParameterOption
                {
                    Value = option.Value,
                    Label = option.Label
                }).ToArray()
            }).ToArray()
        };
    }

    private static MatmonUser CloneUser(MatmonUser source)
    {
        return new MatmonUser
        {
            Id = source.Id,
            Username = source.Username,
            Email = source.Email,
            PasswordHash = string.Empty, // never expose the hash in a read clone
            Role = source.Role,
            IsEnabled = source.IsEnabled,
            CloudLinked = source.CloudLinked,
            RemoteAccessKey = source.RemoteAccessKey,
            CreatedUtc = source.CreatedUtc,
            UpdatedUtc = source.UpdatedUtc,
            LastLoginUtc = source.LastLoginUtc,
            TimeZoneId = source.TimeZoneId,
            TwoFactorEnabled = source.TwoFactorEnabled,
            TotpEnrolledUtc = source.TotpEnrolledUtc
            // TotpSecretProtected intentionally NOT copied (like PasswordHash) - verification stays inside the store.
        };
    }

    // Map/tile cloning is defined once on the domain type (MonitoringMap.Clone) so a newly added field is
    // copied in a single place. These thin wrappers keep the existing call sites.
    private static MonitoringMapTile CloneMapTile(MonitoringMapTile tile) => tile.Clone();

    private static MonitoringMap CloneMap(MonitoringMap source) => source.Clone();

    private static string NormalizeUsername(string username)
    {
        var normalized = username?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("Username is required.");
        }

        if (normalized.Length > 80)
        {
            throw new InvalidOperationException("Username is too long.");
        }

        return normalized;
    }

    private static string NormalizeMapName(string name)
    {
        var normalized = name?.Trim() ?? string.Empty;
        return string.IsNullOrWhiteSpace(normalized) ? "Map" : normalized;
    }

    /// <summary>
    /// Normalizes a saved tile. Starts from <see cref="MonitoringMapTile.Clone"/> and then fixes up only the
    /// fields that need it, rather than hand-constructing a new tile from a field list - that construction
    /// silently DROPPED every property added to the tile afterwards (it cost the widget options and the
    /// image/pin fields exactly once, which is once too often). A new tile property is now carried by default
    /// and only shows up here if it genuinely needs normalizing.
    /// </summary>
    private static IReadOnlyList<MonitoringMapTile> NormalizeMapTiles(
        IReadOnlyList<MonitoringMapTile> tiles,
        int columns,
        int rows)
    {
        return tiles
            .Where(HasContent)
            .Select(tile =>
            {
                var (_, _, defaultColumns, defaultRows) = MonitoringMapTileConstraints.For(tile.Kind);
                var normalized = tile.Clone();

                normalized.Id = tile.Id == Guid.Empty ? Guid.NewGuid() : tile.Id;
                normalized.Title = string.IsNullOrWhiteSpace(tile.Title) ? "Tile" : tile.Title.Trim();
                normalized.ElementId = tile.ElementId == Guid.Empty ? null : tile.ElementId;
                normalized.TargetTag = string.IsNullOrWhiteSpace(tile.TargetTag) ? null : tile.TargetTag.Trim();
                normalized.Text = string.IsNullOrWhiteSpace(tile.Text) ? null : tile.Text.Trim();
                normalized.IconKey = string.IsNullOrWhiteSpace(tile.IconKey) ? null : tile.IconKey.Trim();
                normalized.ColumnSpan = tile.ColumnSpan <= 0 ? defaultColumns : tile.ColumnSpan;
                normalized.RowSpan = tile.RowSpan <= 0 ? defaultRows : tile.RowSpan;
                normalized.BackgroundColor = NormalizeColor(tile.BackgroundColor);
                normalized.AccentColor = NormalizeColor(tile.AccentColor);
                normalized.TextColor = NormalizeColor(tile.TextColor);
                normalized.ListLimit = Math.Clamp(tile.ListLimit, 1, 50);
                normalized.SlaWindowDays = Math.Clamp(tile.SlaWindowDays, 1, 365);
                normalized.GraphWindowHours = MonitoringMapTile.NormalizeGraphWindowHours(tile.GraphWindowHours);
                normalized.ListChannelKey = string.IsNullOrWhiteSpace(tile.ListChannelKey) ? null : tile.ListChannelKey.Trim();
                // Extra targets: trimmed, de-duplicated and capped. The cap is the series cap - more targets
                // than lines would silently drop the ones past it, which reads as "the widget lost my host".
                normalized.TargetTokens = tile.TargetTokens
                    .Select(token => token?.Trim() ?? string.Empty)
                    .Where(token => token.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(16)
                    .ToList();
                normalized.ChannelKey = string.IsNullOrWhiteSpace(tile.ChannelKey) ? null : tile.ChannelKey.Trim();
                // A half-entered or inverted range is not a scale - drop it and fall back to the percent rule
                // rather than rendering a dial whose maths cannot work.
                if (tile.GaugeMin is not { } gaugeMin || tile.GaugeMax is not { } gaugeMax || gaugeMax <= gaugeMin)
                {
                    normalized.GaugeMin = null;
                    normalized.GaugeMax = null;
                }
                normalized.ImageAssetId = tile.ImageAssetId == Guid.Empty ? null : tile.ImageAssetId;
                normalized.Pins = tile.Pins.Select(NormalizePin).ToList();

                MonitoringMapTileConstraints.Clamp(normalized, columns, rows);
                return normalized;
            })
            .ToArray();
    }

    /// <summary>An empty tile is dropped on save. "Empty" has to include the newer content-bearing fields -
    /// a floorplan whose title was cleared still has its picture and its pins.</summary>
    private static bool HasContent(MonitoringMapTile tile) =>
        !string.IsNullOrWhiteSpace(tile.Title)
        || !string.IsNullOrWhiteSpace(tile.Text)
        || tile.ElementId.HasValue
        || !string.IsNullOrWhiteSpace(tile.TargetTag)
        || tile.ImageAssetId.HasValue
        || tile.Pins.Count > 0
        || tile.Kind is MonitoringMapTileKind.Clock or MonitoringMapTileKind.GeoMap or MonitoringMapTileKind.AlertFeed;

    private static MonitoringMapPin NormalizePin(MonitoringMapPin pin)
    {
        // Id is init-only, so a blank one needs a fresh object rather than an assignment.
        var normalized = pin.Id == Guid.Empty
            ? new MonitoringMapPin { Id = Guid.NewGuid() }
            : pin.Clone();
        if (pin.Id == Guid.Empty)
        {
            // Everything Clone carries - the device symbol and the map it opens used to be dropped here.
            normalized.Style = pin.Style;
            normalized.ShowLabel = pin.ShowLabel;
            normalized.Icon = pin.Icon;
            normalized.LinkMapId = pin.LinkMapId;
        }
        normalized.Label = string.IsNullOrWhiteSpace(pin.Label) ? null : pin.Label.Trim();
        normalized.TargetToken = string.IsNullOrWhiteSpace(pin.TargetToken) ? null : pin.TargetToken.Trim();
        normalized.X = Math.Clamp(pin.X, 0, 1);
        normalized.Y = Math.Clamp(pin.Y, 0, 1);
        normalized.Latitude = MonitoringMapGeoProjection.IsValidLatitude(pin.Latitude) ? pin.Latitude : null;
        normalized.Longitude = MonitoringMapGeoProjection.IsValidLongitude(pin.Longitude)
            ? MonitoringMapGeoProjection.WrapLongitude(pin.Longitude!.Value)
            : null;
        return normalized;
    }

    private static string? NormalizeColor(string? color)
    {
        var normalized = color?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (normalized.Length == 7 &&
            normalized[0] == '#' &&
            normalized.Skip(1).All(Uri.IsHexDigit))
        {
            return normalized.ToLowerInvariant();
        }

        return null;
    }

    private sealed class WorkspaceDocument
    {
        /// <summary>How far the schema-migration pipeline has taken this document - see
        /// <see cref="InMemoryMonitoringWorkspaceStore.CurrentSchemaVersion"/> and the registry beside it.
        /// 0 (absent) means "written before the pipeline existed", which runs every step once.</summary>
        public int SchemaVersion { get; set; }

        public ProbeElement RootProbe { get; set; } = default!;

        public List<MonitoringTemplate> Templates { get; set; } = [];

        public List<SensorDefinition> SensorDefinitions { get; set; } = [];

        public List<MatmonUser> Users { get; set; } = [];

        /// <summary>
        /// When the first-run setup (initial admin account) was completed. Null means the workspace
        /// has no provisioned account yet and the setup wizard should run. Existing/seeded installs
        /// are migrated to "completed" on load so the wizard never hijacks a configured instance.
        /// </summary>
        public DateTimeOffset? SetupCompletedUtc { get; set; }

        public List<MonitoringMap> Maps { get; set; } = [];

        /// <summary>The public status pages (Maps > Status pages). Rides the Maps backup section.</summary>
        public List<StatusPage> StatusPages { get; set; } = [];

        public NotificationWorkspaceConfiguration NotificationConfiguration { get; set; } = new();

        public SummaryReportSettings SummaryReport { get; set; } = new();

        /// <summary>The syslog receiver's configuration (off by default). The messages themselves are in syslog.db.</summary>
        public Matmon.Core.Syslog.SyslogSettings Syslog { get; set; } = new();

        /// <summary>The SNMP trap receiver - like <see cref="Syslog"/>, decided on this machine and never carried in a backup.</summary>
        public Matmon.Core.SnmpTraps.SnmpTrapSettings SnmpTraps { get; set; } = new();

        /// <summary>System > Updates (automatic updates, their window) - decided on this machine, never carried in a backup.</summary>
        public Matmon.Host.Services.SelfUpdate.SelfUpdateSettings SelfUpdate { get; set; } = new();

        /// <summary>System > Backup > Settings (the backup passphrase, the backup before an update) - bound to this
        /// installation, never carried in a backup.</summary>
        public WorkspaceBackupSettings BackupSettings { get; set; } = new();

        /// <summary>How the last self-update of this installation ended.</summary>
        public Matmon.Host.Services.SelfUpdate.SelfUpdateOutcome? SelfUpdateOutcome { get; set; }

        /// <summary>Which plugin runs where (System > Plugins) - like the receivers, never carried in a backup.</summary>
        public List<PluginAssignment> Plugins { get; set; } = [];

        /// <summary>The Local Program sensor's allow-list (System > General): what may be executed on this machine and its
        /// probes. Decided here, like the plugins - never carried in a backup.</summary>
        public List<string> AllowedProgramPaths { get; set; } = [];

        /// <summary>This instance's address as people outside reach it (System > General); null = not set.</summary>
        public string? PublicBaseUrl { get; set; }

        /// <summary>Whether /api/mcp answers (System > API tokens). Off by default: an AI assistant gets in only once an admin
        /// decided so here. Instance-bound, never carried in a backup.</summary>
        public bool McpEnabled { get; set; }

        /// <summary>The address an admin last opened the instance at directly - the fallback for public links shown
        /// inside the cloud console, where the request only carries the internal host.</summary>
        public string? LastDirectOrigin { get; set; }

        public CloudConnectionState Cloud { get; set; } = new();

        public CloudConnectionSettings CloudSettings { get; set; } = new();

        /// <summary>Last license token fetched from the cloud (verified offline against the baked public key).</summary>
        public string? LicenseToken { get; set; }

        /// <summary>Managing service partner (name/contact + branding), cached from the cloud on heartbeat.</summary>
        public ServicePartnerInfo? ServicePartner { get; set; }

        /// <summary>System-wide display timezone (IANA id); null = server local.</summary>
        public string? DisplayTimeZoneId { get; set; }

        public List<NotificationSender> NotificationSenders { get; set; } = [];

        public List<NotificationReceiver> NotificationReceivers { get; set; } = [];

        public List<NotificationRule> NotificationRules { get; set; } = [];

        public List<MonitoringAlert> Alerts { get; set; } = [];

        public List<AlertMute> AlertMutes { get; set; } = [];

        /// <summary>Maintenance windows - alerting configuration, carried with the Notifications backup section.</summary>
        public List<MaintenanceWindow> MaintenanceWindows { get; set; } = [];

        /// <summary>Saved reports (Reports) - like the summary report, carried with the Notifications backup section.</summary>
        public List<ReportDefinition> Reports { get; set; } = [];

        /// <summary>The browsers users switched notifications on in (Web Push subscriptions). Instance-bound: never in a backup.</summary>
        public List<PushDevice> PushDevices { get; set; } = [];

        /// <summary>Pending agent enrolment codes (hashed). Instance-bound and short-lived: never in a backup.</summary>
        public List<AgentEnrollment> AgentEnrollments { get; set; } = [];

        /// <summary>Rollout keys (hashed) - one secret for many machines, every one of them approved by an admin. Instance-bound: never in a backup.</summary>
        public List<AgentRolloutKey> AgentRolloutKeys { get; set; } = [];

        /// <summary>Machines that enrolled with a rollout key and wait for approval. Instance-bound: never in a backup.</summary>
        public List<PendingAgent> PendingAgents { get; set; } = [];

        /// <summary>Tokens for the instance's own API (hashed). Instance-bound: never in a backup.</summary>
        public List<ApiToken> ApiTokens { get; set; } = [];

        /// <summary>Apps signed in by device sign-in (the iPhone app; token hashed). Instance-bound: never in a backup.</summary>
        public List<AppDevice> AppDevices { get; set; } = [];

        public List<WorkspaceBackupJob> BackupJobs { get; set; } = [];

        public List<SensorObservation> SensorHistory { get; set; } = [];

        public List<MonitoringEvent> Events { get; set; } = [];

        public List<SensorStatisticsBucket> SensorStatistics { get; set; } = [];

        /// <summary>Backup transport only - the live pictures are files in the MapAssetStore. Cleared on load
        /// like the telemetry sections, so workspace.json never carries image bytes.</summary>
        public List<WorkspaceMapAsset> MapAssets { get; set; } = [];

        /// <summary>Backup transport only - the live MIB files are in data/mibs (MibLibrary). Cleared on load like
        /// the map pictures, so workspace.json never carries them.</summary>
        public List<WorkspaceMibFile> Mibs { get; set; } = [];

        /// <summary>The central log's messages - backup TRANSPORT only (the log lives in syslog.db), always empty in workspace.json.</summary>
        public List<Matmon.Core.Syslog.SyslogMessage> SyslogMessages { get; set; } = [];
    }


    private enum SavePriority
    {
        Configuration,
        Telemetry
    }
}
