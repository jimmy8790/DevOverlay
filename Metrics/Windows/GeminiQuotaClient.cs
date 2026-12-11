using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using DevOverlay.Platform.Windows;

namespace DevOverlay.Metrics.Windows;

/// <summary>One quota window ("5h" or "weekly") of the Gemini model group.</summary>
internal sealed record GeminiQuotaBucket(string Window, double RemainingFraction);

internal enum GeminiQuotaFailure { None, NotFound, Process, Parse }

internal interface IGeminiQuotaClient
{
    GeminiQuotaFailure LastFailure { get; }
    Task<IReadOnlyList<GeminiQuotaBucket>?> QueryAsync(CancellationToken cancellationToken);
}

/// <summary>Runs Antigravity's documented `agy usage --json`; it never reads credentials, tokens or conversations.</summary>
internal sealed class GeminiQuotaClient(Func<string?>? resolveAgy = null) : IGeminiQuotaClient
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<string?> _resolveAgy = resolveAgy ?? FindAgy;
    public GeminiQuotaFailure LastFailure { get; private set; }

    public async Task<IReadOnlyList<GeminiQuotaBucket>?> QueryAsync(CancellationToken cancellationToken)
    {
        LastFailure = GeminiQuotaFailure.None;
        var agy = _resolveAgy();
        if (agy is null) { LastFailure = GeminiQuotaFailure.NotFound; return null; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        Process? process = null;
        try
        {
            process = new Process
            {
                StartInfo = new ProcessStartInfo(agy, "usage --json")
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                }
            };
            if (!process.Start()) { LastFailure = GeminiQuotaFailure.Process; return null; }
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var buckets = process.ExitCode == 0 ? Parse(await output) : null;
            _ = await error;
            if (buckets is null) LastFailure = process.ExitCode == 0 ? GeminiQuotaFailure.Parse : GeminiQuotaFailure.Process;
            RuntimeDiagnostics.Write($"[Gemini] Stage=Result ExitCode={process.ExitCode} Buckets={buckets?.Count ?? 0}");
            return buckets;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LastFailure = GeminiQuotaFailure.Process;
            RuntimeDiagnostics.Write("[Gemini] `agy usage` timed out.");
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            LastFailure = GeminiQuotaFailure.Process;
            RuntimeDiagnostics.Write($"[Gemini] `agy usage` failed: {exception.GetType().Name}");
            return null;
        }
        finally
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            process?.Dispose();
        }
    }

    /// <summary>Takes the "Gemini ..." group; the Claude/GPT group has its own limits and is not shown.</summary>
    internal static IReadOnlyList<GeminiQuotaBucket>? Parse(string json)
    {
        try
        {
            var groups = JsonNode.Parse(json)?["command"]?["data"]?["groups"] as JsonArray;
            var gemini = groups?.FirstOrDefault(group => group?["name"]?.GetValue<string>()?.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) == true);
            if (gemini?["buckets"] is not JsonArray buckets) return null;
            var result = buckets
                .Select(bucket => bucket?["window"]?.GetValue<string>() is { Length: > 0 } window && bucket["remaining_fraction"] is JsonValue fraction && fraction.TryGetValue<double>(out var value)
                    ? new GeminiQuotaBucket(window, Math.Clamp(value, 0, 1)) : null)
                .OfType<GeminiQuotaBucket>().ToList();
            return result.Count > 0 ? result : null;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>agy on PATH first, then the copy T3 Code bundles (its active.json names the release folder).</summary>
    private static string? FindAgy()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { if (Path.Combine(directory.Trim('"'), "agy.exe") is var path && File.Exists(path)) return path; }
            catch (ArgumentException) { }
        }
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "tools", "antigravity-acp", "win32-x64");
            var release = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "active.json")))?["releaseId"]?.GetValue<string>();
            // Reject anything that is not a plain folder name so a crafted active.json cannot point outside versions\.
            return release is { Length: > 0 } && release == Path.GetFileName(release) && Path.Combine(root, "versions", release, "agy.exe") is var bundled && File.Exists(bundled) ? bundled : null;
        }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }
}
