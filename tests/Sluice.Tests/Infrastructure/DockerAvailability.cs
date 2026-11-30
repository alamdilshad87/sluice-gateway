using System.Diagnostics;

namespace Sluice.Tests.Infrastructure;

/// <summary>
/// Decides whether Docker-backed tests run. Without Docker they are skipped (not failed), so
/// <c>dotnet test</c> stays green on a laptop with Docker Desktop stopped. CI sets
/// <c>REQUIRE_DOCKER=true</c> so a broken Docker setup fails the build instead of silently skipping.
/// </summary>
public static class DockerAvailability
{
    private static readonly Lazy<bool> Available = new(Probe);

    public static bool Required =>
        string.Equals(Environment.GetEnvironmentVariable("REQUIRE_DOCKER"), "true", StringComparison.OrdinalIgnoreCase);

    public static bool IsAvailable => Available.Value;

    /// <summary>Call at the start of every Docker-backed test.</summary>
    public static void SkipIfUnavailable()
    {
        if (Required) return; // let the test run and fail loudly
        Skip.IfNot(IsAvailable, "Docker is not available; skipping Redis integration test. Start Docker to run it.");
    }

    private static bool Probe()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("docker", "info --format {{.ServerVersion}}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null) return false;
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false; // docker CLI not installed
        }
    }
}
