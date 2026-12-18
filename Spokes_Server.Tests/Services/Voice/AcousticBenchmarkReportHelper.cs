using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Spokes_Server.Core.Services.Communication.Voice.Dsp;

namespace Spokes_Server.Tests.Services.Voice;

/// <summary>
/// Quantitative benchmark result for a simulated scenario in automated evaluation tests.
/// </summary>
internal sealed record AcousticBenchmarkScenarioResult(
    string ScenarioName,
    string Description,
    double GroundTruthDelayMs,
    double DetectedDelayMs,
    double LatencyErrorMs,
    double ConvergenceTimeMs,
    double BleedSuppressionErleDb,
    double DoubleTalkSiSdrBeforeDb,
    double DoubleTalkSiSdrAfterDb,
    double DoubleTalkSiSdrImprovementDb,
    double LogSpectralDistortionDb,
    double PrimarySpeechRetentionPercent,
    double FalseGatePercent,
    int ClicksInjected,
    int ClicksRejected,
    PhysicalRoomDiagnosticSnapshot Snapshot);

internal static class AcousticBenchmarkReportHelper
{
    public static string FormatBenchmarkScenarioReport(AcousticBenchmarkScenarioResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var sb = new StringBuilder();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "=== BENCHMARK SCENARIO: {0} ===", result.ScenarioName));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Description: {0}", result.Description));
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Latency: True={0:+0.0;-0.0;0.0}ms | Detected={1:+0.0;-0.0;0.0}ms | Error={2:F2}ms | LockTime={3:F0}ms",
            result.GroundTruthDelayMs,
            result.DetectedDelayMs,
            result.LatencyErrorMs,
            result.ConvergenceTimeMs));
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Cancellation: BleedSuppression(ERLE)={0:F1}dB | PrimaryRetention={1:F1}% | FalseGate={2:F2}% | ClicksRejected={3}/{4}",
            result.BleedSuppressionErleDb,
            result.PrimarySpeechRetentionPercent,
            result.FalseGatePercent,
            result.ClicksRejected,
            result.ClicksInjected));

        if (Math.Abs(result.DoubleTalkSiSdrImprovementDb) > 0.001 || Math.Abs(result.DoubleTalkSiSdrAfterDb) > 0.001)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "Double-Talk: SI-SDR Before={0:F1}dB -> After={1:F1}dB (Delta={2:+0.0;-0.0;0.0}dB) | SpectralDistortion(LSD)={3:F2}dB",
                result.DoubleTalkSiSdrBeforeDb,
                result.DoubleTalkSiSdrAfterDb,
                result.DoubleTalkSiSdrImprovementDb,
                result.LogSpectralDistortionDb));
        }

        sb.AppendLine();
        AcousticRoomDiagnosticReportFormatter.AppendParticipantsSection(sb, result.Snapshot, null, null);
        sb.AppendLine();
        AcousticRoomDiagnosticReportFormatter.AppendPairwiseMatrixSection(sb, result.Snapshot, null);
        if (result.Snapshot.Warnings.Count > 0)
        {
            sb.AppendLine();
            AcousticRoomDiagnosticReportFormatter.AppendWarningsSection(sb, result.Snapshot, null);
        }
        sb.AppendLine("==============================================");

        return sb.ToString();
    }

    public static string FormatBenchmarkSuiteSummary(IReadOnlyList<AcousticBenchmarkScenarioResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        var sb = new StringBuilder();
        sb.AppendLine("=== SPOKES PHYSICAL ROOM DSP BENCHMARK SUITE REPORT (AGENT-READY) ===");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "ExecutedAt: {0:yyyy-MM-ddTHH:mm:ssZ} | Scenarios: {1}", DateTime.UtcNow, results.Count));
        sb.AppendLine();
        sb.AppendLine("| Scenario | True Lag | Est Lag | Lag Err | Lock ms | ERLE (dB) | DT dSI-SDR | Retention | FalseGate |");
        sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");

        foreach (var r in results)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "| {0} | {1:+0.0;-0.0;0.0}ms | {2:+0.0;-0.0;0.0}ms | {3:F2}ms | {4:F0}ms | {5:F1} dB | {6:+0.0;-0.0;0.0} dB | {7:F1}% | {8:F1}% |",
                r.ScenarioName,
                r.GroundTruthDelayMs,
                r.DetectedDelayMs,
                r.LatencyErrorMs,
                r.ConvergenceTimeMs,
                r.BleedSuppressionErleDb,
                r.DoubleTalkSiSdrImprovementDb,
                r.PrimarySpeechRetentionPercent,
                r.FalseGatePercent));
        }

        sb.AppendLine();
        foreach (var r in results)
        {
            sb.AppendLine(FormatBenchmarkScenarioReport(r));
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
