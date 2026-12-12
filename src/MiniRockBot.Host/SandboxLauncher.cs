using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Host;

/// <summary>Sandbox settings, bound from the <c>Sandbox</c> configuration section.</summary>
public sealed class SandboxSettings
{
    /// <summary><c>Docker</c> starts a local container; <c>External</c> uses <see cref="Url"/> and <see cref="Token"/>.</summary>
    public string Mode { get; set; } = "Docker";

    public string Image { get; set; } = "minirockbot-sandbox:dev";

    public string ContainerName { get; set; } = "minirockbot-sandbox";

    /// <summary>Host directory mounted at <c>/work</c>. Default: <c>workspace</c> under the kernel's data directory.</summary>
    public string? WorkspaceDirectory { get; set; }

    public string? Url { get; set; }

    public string? Token { get; set; }
}

/// <summary>
/// Starts the sandbox before the host takes requests and removes it when the host stops. In
/// Docker mode it runs one container with a fresh token, the API published on 127.0.0.1 only.
/// </summary>
public sealed class SandboxLauncher(
    SandboxSettings settings, KernelOptions kernel, SandboxConnection connection,
    ILogger<SandboxLauncher> logger) : IHostedService
{
    private bool _started;

    public async Task StartAsync(CancellationToken ct)
    {
        if (string.Equals(settings.Mode, "External", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(settings.Token))
                throw new InvalidOperationException("Sandbox:Mode is External, so Sandbox:Url and Sandbox:Token must be set.");
            connection.BaseAddress = WithSlash(settings.Url);
            connection.Token = settings.Token;
            return;
        }

        var workspace = Path.GetFullPath(settings.WorkspaceDirectory ?? Path.Combine(kernel.DataDirectory, "workspace"));
        Directory.CreateDirectory(workspace);

        if ((await DockerAsync(ct, "image", "inspect", settings.Image)).ExitCode != 0)
            throw new InvalidOperationException(
                $"The sandbox image '{settings.Image}' is not built. From the repository root, run: " +
                $"docker build -t {settings.Image} -f src/MiniRockBot.Sandbox/Dockerfile .");

        await DockerAsync(ct, "rm", "-f", settings.ContainerName);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        List<string> run = ["run", "-d", "--name", settings.ContainerName, "-p", "127.0.0.1::8080",
            "-v", $"{workspace}:/work", "-e", "Sandbox__Token"];
        if (OperatingSystem.IsLinux())
        {
            // A bind mount keeps the host's owner; run as the host user so the workspace is writable.
            run.AddRange(["--user", $"{geteuid()}:{getegid()}", "-e", "HOME=/tmp"]);
        }
        run.Add(settings.Image);
        // The token travels in the docker CLI's environment, not on its command line.
        var started = await DockerAsync(ct, [.. run], ("Sandbox__Token", token));
        if (started.ExitCode != 0)
            throw new InvalidOperationException($"The sandbox did not start: {started.Error}");
        _started = true;

        var port = await DockerAsync(ct, "port", settings.ContainerName, "8080/tcp");
        var address = port.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => l.StartsWith("127.0.0.1:", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"The sandbox's port could not be read: {port.Output}{port.Error}");
        connection.BaseAddress = new Uri($"http://{address}/");
        connection.Token = token;

        await WaitUntilHealthyAsync(ct);
        logger.LogInformation("Sandbox {Container} is up at {Address}, workspace {Workspace}",
            settings.ContainerName, connection.BaseAddress, workspace);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_started)
            await DockerAsync(ct, "rm", "-f", settings.ContainerName);
    }

    private async Task WaitUntilHealthyAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                using var response = await http.GetAsync(new Uri(connection.BaseAddress!, "health"), ct);
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) when (DateTime.UtcNow < deadline)
            {
            }
            if (DateTime.UtcNow >= deadline)
            {
                var logs = await DockerAsync(ct, "logs", "--tail", "20", settings.ContainerName);
                throw new InvalidOperationException($"The sandbox did not become healthy in 30 seconds. Its log:\n{logs.Output}{logs.Error}");
            }
            await Task.Delay(250, ct);
        }
    }

    private static Task<(int ExitCode, string Output, string Error)> DockerAsync(CancellationToken ct, params string[] args) =>
        DockerAsync(ct, args, environment: null);

    private static async Task<(int ExitCode, string Output, string Error)> DockerAsync(
        CancellationToken ct, string[] args, (string Name, string Value)? environment)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        if (environment is { } env)
            start.Environment[env.Name] = env.Value;

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not start docker.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"The sandbox needs Docker, which could not be run: {ex.Message}", ex);
        }
        using var _ = process;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }

    private static Uri WithSlash(string url) => new(url.EndsWith('/') ? url : url + "/");

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern uint getegid();
}
