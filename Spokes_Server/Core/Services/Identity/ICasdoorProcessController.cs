using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Spokes_Server.Core.Services.Identity;

/// <summary>
/// Canonical controller for starting, stopping, restarting, and verifying readiness
/// of the built-in Casdoor process managed by supervisord inside the Spokes container.
/// </summary>
public interface ICasdoorProcessController
{
    bool IsAvailable { get; }
    Task<bool> StopAsync(CancellationToken cancellationToken = default);
    Task<bool> RestartAsync(CancellationToken cancellationToken = default);
    Task<bool> WaitForOidcReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

public sealed class SupervisorCasdoorProcessController : ICasdoorProcessController
{
    private const string SupervisorSocketPath = "/var/run/supervisor.sock";
    private const string OidcDiscoveryUrl = "http://127.0.0.1:8000/.well-known/openid-configuration";

    private readonly ILogger? _logger;
    private readonly IHttpClientFactory? _httpClientFactory;

    public SupervisorCasdoorProcessController(
        ILogger<SupervisorCasdoorProcessController>? logger = null,
        IHttpClientFactory? httpClientFactory = null)
        : this((ILogger?)logger, httpClientFactory)
    {
    }

    internal SupervisorCasdoorProcessController(
        ILogger? logger,
        IHttpClientFactory? httpClientFactory = null)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    public bool IsAvailable =>
        !OperatingSystem.IsWindows() && File.Exists(SupervisorSocketPath);

    public async Task<bool> StopAsync(CancellationToken cancellationToken = default)
    {
        var (ok, exitCode, output, error) = await RunSupervisorCtlAsync("stop casdoor", cancellationToken);
        if (!ok) return false;

        if (!string.IsNullOrWhiteSpace(error))
        {
            _logger?.LogWarning("[Casdoor Lifecycle] supervisorctl stop casdoor stderr: {Error}", error.Trim());
        }

        _logger?.LogInformation("[Casdoor Lifecycle] supervisorctl stop casdoor (exit {ExitCode}): {Output}", exitCode, output.Trim());
        return exitCode == 0 ||
               output.Contains("stopped", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("not running", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
    {
        var (ok, exitCode, output, error) = await RunSupervisorCtlAsync("restart casdoor", cancellationToken);
        if (!ok) return false;

        if (!string.IsNullOrWhiteSpace(error))
        {
            _logger?.LogWarning("[Casdoor Lifecycle] supervisorctl restart casdoor stderr: {Error}", error.Trim());
        }

        _logger?.LogInformation("[Casdoor Lifecycle] supervisorctl restart casdoor (exit {ExitCode}): {Output}", exitCode, output.Trim());

        // When casdoor was previously STOPPED (e.g. fresh container), 'supervisorctl restart casdoor'
        // outputs 'casdoor: ERROR (not running)' followed by 'casdoor: started' with a non-zero exit code.
        return exitCode == 0 || output.Contains("started", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> WaitForOidcReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        using var fallbackClient = _httpClientFactory == null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(2) }
            : null;

        while (sw.Elapsed < timeout && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = _httpClientFactory?.CreateClient() ?? fallbackClient!;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));

                using var response = await client.GetAsync(OidcDiscoveryUrl, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    _logger?.LogInformation("[Casdoor Lifecycle] Built-in Casdoor OIDC discovery ready after {Elapsed:0.0}s.", sw.Elapsed.TotalSeconds);
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Casdoor is still starting up
            }

            await Task.Delay(250, cancellationToken);
        }

        _logger?.LogWarning("[Casdoor Lifecycle] Built-in Casdoor OIDC discovery did not become ready within {Timeout:0.0}s.", timeout.TotalSeconds);
        return false;
    }

    private async Task<(bool Started, int ExitCode, string Output, string Error)> RunSupervisorCtlAsync(
        string arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo("supervisorctl", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(psi);
            if (process == null)
            {
                return (false, -1, string.Empty, "Process.Start returned null.");
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);

            return (true, process.ExitCode, await outputTask, await errorTask);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[Casdoor Lifecycle] Failed to run 'supervisorctl {Arguments}'.", arguments);
            return (false, -1, string.Empty, ex.Message);
        }
    }
}
