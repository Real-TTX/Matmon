using System.Security.Cryptography;
using Matmon.Core.Domain;

namespace Matmon.Host.Services.Api;

/// <summary>
/// Device sign-in for the native apps (OAuth device-flow shape, the same contract as MatDo / MatPhoto - MatKit
/// <c>DeviceSignIn</c>): the app starts a sign-in and gets a secret device code plus a short user code; the user opens
/// <c>/account/apps/link?code=ABCD-EFGH</c> signed in and allows or denies it; the app polls with its device code and, once
/// allowed, gets its token (the AppDevice is created then). Pending sign-ins live in memory only, for 10 minutes - a restart
/// simply makes the app start again. At most <see cref="MaxPending"/> wait at once (the start endpoint is anonymous).
/// </summary>
public sealed class AppDeviceSignIns
{
    public const int ExpiresInSeconds = 600;
    public const int IntervalSeconds = 3;
    public const int MaxPending = 500;

    // RFC 8628 §6.1: consonants only - no vowels (no words), no 0/O, 1/I lookalikes.
    private const string UserCodeAlphabet = "BCDFGHJKLMNPQRSTVWXZ";

    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _byDeviceCode = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Pending> _byUserCode = new(StringComparer.Ordinal);

    private sealed class Pending
    {
        public required string DeviceCode { get; init; }
        public required string UserCode { get; init; }
        public required string Client { get; init; }
        public required string DeviceName { get; init; }
        public required DateTimeOffset ExpiresUtc { get; init; }
        public AppSignInStatus Status { get; set; } = AppSignInStatus.Pending;
        public Guid? UserId { get; set; }
    }

    /// <summary>A new sign-in, or null when too many wait already.</summary>
    public AppSignInStart? Start(string? client, string? deviceName, DateTimeOffset now)
    {
        var cleanClient = Clean(client, 40, "app");
        var cleanName = Clean(deviceName, 80, "App");
        lock (_gate)
        {
            Prune(now);
            if (_byDeviceCode.Count >= MaxPending)
            {
                return null;
            }

            string userCode;
            do
            {
                userCode = NewUserCode();
            }
            while (_byUserCode.ContainsKey(userCode));

            var pending = new Pending
            {
                DeviceCode = AppDeviceSecret.Base64Url(RandomNumberGenerator.GetBytes(32)),
                UserCode = userCode,
                Client = cleanClient,
                DeviceName = cleanName,
                ExpiresUtc = now.AddSeconds(ExpiresInSeconds)
            };
            _byDeviceCode[pending.DeviceCode] = pending;
            _byUserCode[pending.UserCode] = pending;
            return new AppSignInStart(pending.DeviceCode, pending.UserCode, ExpiresInSeconds, IntervalSeconds);
        }
    }

    /// <summary>A sign-in still waiting for the user, by its user code (any case, dash optional), or null.</summary>
    public AppSignInRequest? Find(string? userCode, DateTimeOffset now)
    {
        var code = NormalizeUserCode(userCode);
        lock (_gate)
        {
            return code is not null && _byUserCode.TryGetValue(code, out var pending) && pending.ExpiresUtc > now && pending.Status == AppSignInStatus.Pending
                ? new AppSignInRequest(pending.UserCode, pending.Client, pending.DeviceName, pending.ExpiresUtc)
                : null;
        }
    }

    /// <summary>The user allowed it: the next poll hands the app its token for <paramref name="userId"/>.</summary>
    public bool Approve(string? userCode, Guid userId, DateTimeOffset now) => Decide(userCode, now, AppSignInStatus.Approved, userId);

    /// <summary>The user refused it: the next poll tells the app so.</summary>
    public bool Deny(string? userCode, DateTimeOffset now) => Decide(userCode, now, AppSignInStatus.Denied, null);

    private bool Decide(string? userCode, DateTimeOffset now, AppSignInStatus status, Guid? userId)
    {
        var code = NormalizeUserCode(userCode);
        lock (_gate)
        {
            if (code is null || !_byUserCode.TryGetValue(code, out var pending) || pending.ExpiresUtc <= now || pending.Status != AppSignInStatus.Pending)
            {
                return false;
            }

            pending.Status = status;
            pending.UserId = userId;
            return true;
        }
    }

    /// <summary>What the app's poll gets. An allowed or denied sign-in is answered ONCE and then forgotten; an unknown device
    /// code is answered like an expired one.</summary>
    public AppSignInPoll Poll(string? deviceCode, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(deviceCode) || !_byDeviceCode.TryGetValue(deviceCode.Trim(), out var pending))
            {
                return new AppSignInPoll(AppSignInStatus.Expired, null, null, null);
            }

            if (pending.Status == AppSignInStatus.Pending && pending.ExpiresUtc <= now)
            {
                Remove(pending);
                return new AppSignInPoll(AppSignInStatus.Expired, null, null, null);
            }

            if (pending.Status == AppSignInStatus.Pending)
            {
                return new AppSignInPoll(AppSignInStatus.Pending, null, null, null);
            }

            Remove(pending);
            return new AppSignInPoll(pending.Status, pending.UserId, pending.DeviceName, pending.Client);
        }
    }

    /// <summary>"abcd efgh", "ABCDEFGH", "abcd-efgh" → "ABCD-EFGH"; null when it cannot be a user code.</summary>
    public static string? NormalizeUserCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var letters = new string(code.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return letters.Length == 8 && letters.All(UserCodeAlphabet.Contains) ? letters[..4] + "-" + letters[4..] : null;
    }

    private static string NewUserCode()
    {
        Span<char> chars = stackalloc char[9];
        for (var index = 0; index < 9; index++)
        {
            chars[index] = index == 4 ? '-' : UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        }
        return new string(chars);
    }

    private static string Clean(string? text, int max, string fallback)
    {
        var clean = new string((text ?? string.Empty).Where(character => !char.IsControl(character)).ToArray()).Trim();
        return clean.Length == 0 ? fallback : clean[..Math.Min(clean.Length, max)];
    }

    private void Prune(DateTimeOffset now)
    {
        // an expired one is kept a little longer so a late poll still hears "expired_token" (it would anyway: unknown = expired)
        foreach (var stale in _byDeviceCode.Values.Where(pending => pending.ExpiresUtc.AddMinutes(5) <= now).ToList())
        {
            Remove(stale);
        }
    }

    private void Remove(Pending pending)
    {
        _byDeviceCode.Remove(pending.DeviceCode);
        _byUserCode.Remove(pending.UserCode);
    }
}

public enum AppSignInStatus { Pending, Approved, Denied, Expired }

public sealed record AppSignInStart(string DeviceCode, string UserCode, int ExpiresIn, int Interval);

public sealed record AppSignInRequest(string UserCode, string Client, string DeviceName, DateTimeOffset ExpiresUtc);

public sealed record AppSignInPoll(AppSignInStatus Status, Guid? UserId, string? DeviceName, string? Client);
