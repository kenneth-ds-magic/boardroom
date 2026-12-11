using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoardRoom.Api.Data;
using BoardRoom.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace BoardRoom.Api.Services;

/// <summary>
/// Resolves the public base URL used in outbound emails and calendar invites.
/// Priority:
/// 1. Explicit non-localhost environment variable (APP_BASE_URL, BASE_URL, App__BaseUrl)
/// 2. Public (non-localhost) origin of the triggering HTTP request (Origin / Referer / X-Forwarded-*)
/// 3. Last observed public origin from any incoming HTTP request (supports background reminder jobs)
/// 4. Explicit localhost environment variable (local dev)
/// 5. Localhost origin of the triggering HTTP request
/// 6. appsettings.json App:BaseUrl
/// 7. Fallback http://localhost:8088
/// </summary>
public class BaseUrlResolver
{
    private readonly IConfiguration _cfg;
    private volatile string? _lastObservedPublicBaseUrl;

    public BaseUrlResolver(IConfiguration cfg) { _cfg = cfg; }

    public void ObserveRequest(HttpContext? ctx)
    {
        var candidate = ExtractFromHttpContext(ctx);
        if (!string.IsNullOrWhiteSpace(candidate) && !IsLocalOrInternal(candidate))
            _lastObservedPublicBaseUrl = candidate;
    }

    public string Resolve(string? requestBaseUrl = null)
    {
        var envUrl = GetExplicitEnvBaseUrl();
        var reqUrl = Normalize(requestBaseUrl);

        // 1. Explicit production env var is authoritative.
        if (!string.IsNullOrWhiteSpace(envUrl) && !IsLocalOrInternal(envUrl))
            return envUrl;

        // 2. Real public domain from the triggering HTTP request.
        if (!string.IsNullOrWhiteSpace(reqUrl) && !IsLocalOrInternal(reqUrl))
            return reqUrl;

        // 3. Cached public domain observed from earlier requests (for background timers).
        var observed = _lastObservedPublicBaseUrl;
        if (!string.IsNullOrWhiteSpace(observed) && !IsLocalOrInternal(observed))
            return observed;

        // 4. Explicit localhost env var (local Docker dev).
        if (!string.IsNullOrWhiteSpace(envUrl))
            return envUrl;

        // 5. Localhost request origin (e.g. Vite dev server).
        if (!string.IsNullOrWhiteSpace(reqUrl))
            return reqUrl;

        // 6. appsettings.json App:BaseUrl.
        var appCfgUrl = Normalize(_cfg["App:BaseUrl"]);
        if (!string.IsNullOrWhiteSpace(appCfgUrl))
            return appCfgUrl;

        return "http://localhost:8088";
    }

    public string? ExtractFromHttpContext(HttpContext? ctx)
    {
        if (ctx is null) return null;

        // Browsers always send Origin on POST/PUT/DELETE with the exact public scheme + host + port.
        var origin = ctx.Request.Headers["Origin"].FirstOrDefault();
        var normalizedOrigin = NormalizeOrigin(origin);
        if (!string.IsNullOrWhiteSpace(normalizedOrigin) && !IsInternalServiceHost(normalizedOrigin))
            return normalizedOrigin;

        // Fallback to Referer's authority (scheme + host + port only) if present.
        var referer = ctx.Request.Headers["Referer"].FirstOrDefault();
        var normalizedReferer = NormalizeOrigin(referer);
        if (!string.IsNullOrWhiteSpace(normalizedReferer) && !IsInternalServiceHost(normalizedReferer))
            return normalizedReferer;

        // Fallback to forwarded headers (X-Forwarded-Proto + X-Forwarded-Host / Host).
        var forwardedProto = FirstHeaderValue(ctx.Request.Headers["X-Forwarded-Proto"]);
        var scheme = string.Equals(forwardedProto, "https", StringComparison.OrdinalIgnoreCase) ? "https"
                   : string.Equals(forwardedProto, "http", StringComparison.OrdinalIgnoreCase) ? "http"
                   : ctx.Request.Scheme;

        var forwardedHost = FirstHeaderValue(ctx.Request.Headers["X-Forwarded-Host"]);
        var host = !string.IsNullOrWhiteSpace(forwardedHost)
            ? forwardedHost
            : (ctx.Request.Host.HasValue ? ctx.Request.Host.Value : null);

        if (!string.IsNullOrWhiteSpace(host))
        {
            var combined = NormalizeOrigin($"{scheme}://{host}");
            if (!string.IsNullOrWhiteSpace(combined) && !IsInternalServiceHost(combined))
                return combined;
        }

        return null;
    }

    private static string? GetExplicitEnvBaseUrl()
    {
        string?[] candidates =
        {
            Environment.GetEnvironmentVariable("APP_BASE_URL"),
            Environment.GetEnvironmentVariable("BASE_URL"),
            Environment.GetEnvironmentVariable("App__BaseUrl")
        };

        foreach (var raw in candidates)
        {
            var normalized = Normalize(raw);
            if (!string.IsNullOrWhiteSpace(normalized))
                return normalized;
        }
        return null;
    }

    private static string? FirstHeaderValue(Microsoft.Extensions.Primitives.StringValues values)
    {
        var raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Split(',')[0].Trim();
    }

    private static string? NormalizeOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        return string.IsNullOrEmpty(path)
            ? uri.GetLeftPart(UriPartial.Authority).TrimEnd('/')
            : $"{uri.GetLeftPart(UriPartial.Authority)}{path}".TrimEnd('/');
    }

    private static bool IsLocalOrInternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return true;
        var h = uri.Host.ToLowerInvariant();
        return h == "localhost"
            || h == "127.0.0.1"
            || h == "::1"
            || h == "0.0.0.0"
            || h.EndsWith(".localhost")
            || IsInternalHostName(h);
    }

    private static bool IsInternalServiceHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return true;
        return IsInternalHostName(uri.Host.ToLowerInvariant());
    }

    private static bool IsInternalHostName(string host) =>
        host == "api" || host == "web" || host == "host.docker.internal";
}

/// <summary>
/// Issues personalized, expiring secure links for registered Users or ExternalContacts.
/// The raw token is returned once (for the email); only its SHA-256 hash is persisted.
/// </summary>
public class SecureLinkService
{
    private readonly AppDbContext _db;
    private readonly IConfiguration _cfg;
    private readonly BaseUrlResolver _baseUrl;
    public SecureLinkService(AppDbContext db, IConfiguration cfg, BaseUrlResolver baseUrl)
    { _db = db; _cfg = cfg; _baseUrl = baseUrl; }

    public Task<string> IssueForUserAsync(Guid userId, LinkResource resource, Guid resourceId, string? requestBaseUrl = null, CancellationToken ct = default)
        => IssueAsync(userId, null, resource, resourceId, requestBaseUrl, ct);

    public Task<string> IssueForContactAsync(Guid contactId, LinkResource resource, Guid resourceId, string? requestBaseUrl = null, CancellationToken ct = default)
        => IssueAsync(null, contactId, resource, resourceId, requestBaseUrl, ct);

    public async Task<string> IssueAsync(Guid? userId, Guid? contactId, LinkResource resource, Guid resourceId, string? requestBaseUrl = null, CancellationToken ct = default)
    {
        if (userId is null == contactId is null)
            throw new ArgumentException("Exactly one of userId / contactId must be provided.");
        var raw = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _db.SecureLinkTokens.Add(new SecureLinkToken
        {
            TokenHash = Hash(raw),
            UserId = userId,
            ContactId = contactId,
            Resource = resource,
            ResourceId = resourceId,
            ExpiresAt = DateTime.UtcNow.AddDays(_cfg.GetValue<int>("App:SecureLinkLifetimeDays", 30))
        });
        await _db.SaveChangesAsync(ct);
        var baseUrl = _baseUrl.Resolve(requestBaseUrl);
        return $"{baseUrl}/portal/{raw}";
    }

    public async Task<SecureLinkToken?> ValidateAsync(string rawToken, CancellationToken ct = default)
    {
        var t = await _db.SecureLinkTokens.FirstOrDefaultAsync(x => x.TokenHash == Hash(rawToken), ct);
        if (t is null || t.Revoked || t.ExpiresAt < DateTime.UtcNow) return null;
        t.LastAccessedAt = DateTime.UtcNow;
        t.AccessCount++;
        await _db.SaveChangesAsync(ct);
        return t;
    }

    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
}

public class AuditService
{
    private readonly AppDbContext _db;
    public AuditService(AppDbContext db) { _db = db; }

    public async Task LogAsync(string action, string resourceType, Guid? resourceId,
        object? details = null, Guid? actorUserId = null, string? ip = null, CancellationToken ct = default)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId,
            ActorUserId = actorUserId,
            IpAddress = ip,
            DetailsJson = details is null ? "{}" : JsonSerializer.Serialize(details)
        });
        await _db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Local filesystem storage in a directory outside the web root (App:FileStorageRoot).
/// Chunked uploads: chunks land in tmp/, assembled on completion, SHA-256 recorded.
/// Swap this class for a MinIO/S3 implementation without touching controllers.
/// </summary>
public class FileStorageService
{
    private readonly string _root;
    public FileStorageService(IConfiguration cfg)
    {
        _root = cfg["App:FileStorageRoot"] ?? "/var/boardroom/files";
        Directory.CreateDirectory(Path.Combine(_root, "tmp"));
        Directory.CreateDirectory(Path.Combine(_root, "papers"));
    }

    public string TempPathFor(Guid sessionId) => Path.Combine(_root, "tmp", sessionId.ToString());

    public async Task SaveChunkAsync(Guid sessionId, int index, Stream chunk, CancellationToken ct)
    {
        var dir = TempPathFor(sessionId);
        Directory.CreateDirectory(dir);
        await using var fs = File.Create(Path.Combine(dir, $"{index:D6}.part"));
        await chunk.CopyToAsync(fs, ct);
    }

    public async Task<(string relativePath, long size, string sha256)> AssembleAsync(
        Guid sessionId, Guid paperId, int version, string fileName, CancellationToken ct)
    {
        var dir = TempPathFor(sessionId);
        var parts = Directory.GetFiles(dir, "*.part").OrderBy(p => p).ToList();
        var safeName = Path.GetFileName(fileName);
        var rel = Path.Combine("papers", paperId.ToString(), $"v{version}", safeName);
        var abs = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);

        using var sha = SHA256.Create();
        await using (var outFs = File.Create(abs))
        await using (var hashing = new CryptoStream(outFs, sha, CryptoStreamMode.Write))
        {
            foreach (var part in parts)
            {
                await using var inFs = File.OpenRead(part);
                await inFs.CopyToAsync(hashing, ct);
            }
        }
        Directory.Delete(dir, recursive: true);
        var info = new FileInfo(abs);
        return (rel, info.Length, Convert.ToHexString(sha.Hash!).ToLowerInvariant());
    }

    public Stream OpenRead(string relativePath)
    {
        var abs = Path.GetFullPath(Path.Combine(_root, relativePath));
        if (!abs.StartsWith(Path.GetFullPath(_root))) throw new UnauthorizedAccessException("Path traversal blocked");
        return File.OpenRead(abs);
    }

    public void DeletePaperFiles(Guid paperId)
    {
        var paperDir = Path.Combine(_root, "papers", paperId.ToString());
        if (Directory.Exists(paperDir))
        {
            try { Directory.Delete(paperDir, recursive: true); } catch { }
        }
    }

    public string TempMinutesPdfPath(Guid meetingId) => Path.Combine(_root, "tmp", $"minutes_{meetingId}.pdf");

    public async Task SaveTempMinutesPdfAsync(Guid meetingId, Stream pdfStream, CancellationToken ct)
    {
        var path = TempMinutesPdfPath(meetingId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var fs = File.Create(path);
        await pdfStream.CopyToAsync(fs, ct);
    }

    public void DeleteTempMinutesPdf(Guid meetingId)
    {
        var path = TempMinutesPdfPath(meetingId);
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }
}
