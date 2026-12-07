namespace Spokes_Server.Core.Services.Communication.Voice.Dsp;

using System;
using System.Collections.Generic;

/// <summary>
/// Real-time gate state of a participant's microphone stream in a <see cref="Spokes_Server.Core.Models.Communication.PhysicalVoiceRoom"/>.
/// </summary>
public enum AcousticGateState
{
    Open = 0,
    GatedBleed = 1,
    DoubleTalkSubtraction = 2
}

/// <summary>
/// Represents the learned acoustic relationship from speaker <see cref="SourceUserId"/> (Mic i)
/// to listener <see cref="TargetUserId"/> (Mic j) within the same physical room.
/// </summary>
public sealed record PairwiseAcousticCalibration(
    string SourceUserId,
    string TargetUserId,
    int DelaySamples48k,
    double DelayMs,
    float BleedGainLinear,
    double BleedAttenuationDb,
    double Confidence,
    bool IsReciprocalPrior = false,
    double PeakEnvelopeCorrelation = 0.0,
    double PeakWaveformCorrelation = 0.0,
    bool IsLiveVerified = true);

/// <summary>
/// Decomposed physical acoustics vs client DSP/clock offset between two participants once both directions are observed.
/// </summary>
public sealed record BidirectionalAcousticDecomposition(
    string UserAId,
    string UserBId,
    double AirPropagationMs,
    double EstimatedDistanceMeters,
    double RelativeDspOffsetMs,
    bool BothDirectionsDirectlyLocked);

/// <summary>
/// Live per-participant DSP metrics within an active physical room processor.
/// </summary>
public sealed record ParticipantRoomDspTelemetry(
    string UserId,
    AcousticGateState CurrentGateState,
    float CurrentGain,
    double RecentVocalRmsDbFs,
    int EffectiveLookaheadMs,
    double ClockDriftCompensatedMs,
    int TotalSubFramesProcessed,
    int SpeechSubFrames,
    int GatedBleedSubFrames,
    int DoubleTalkSubFrames,
    int RejectedClickTransients,
    double AchievedBleedSuppressionDb,
    double PostDspResidualDbFs,
    double ClientProcessingDelayMs = 0.0,
    double ServerToClientDelayMs = 0.0,
    double PeakRawInputDbFs = -100.0,
    int ClippedSampleCount = 0,
    double AppliedMakeupGainDb = 0.0);

/// <summary>
/// Compact 250ms timeline bucket capturing room activity, gate transitions, and anomalies for agent debugging.
/// </summary>
public sealed record AcousticTimelineBucket(
    double StartTimeSeconds,
    double EndTimeSeconds,
    string? DominantSpeakerUserId,
    double DominantVocalDbFs,
    IReadOnlyDictionary<string, AcousticGateState> ParticipantGateStates,
    int ClickTransientsRejected,
    string? EventSummary);

public enum AcousticDiagnosticWarningCode
{
    InsufficientDevices = 0,
    LowVocalActivity = 1,
    InputClipping = 2,
    DirectionUncalibrated = 3,
    TargetMicAgcBoost = 4,
    HighAcousticBleed = 5,
    LargeNegativeLatency = 6,
    NotAuthorized = 7,
    InsufficientEnrolledDevices = 8,
    WaitingForAudioFrames = 9
}

public sealed record AcousticRoomDiagnosticWarning(
    AcousticDiagnosticWarningCode Code,
    string? PrimaryUserId = null,
    string? SecondaryUserId = null,
    double MetricValue = 0.0,
    int IntValue = 0,
    double SecondaryMetricValue = 0.0)
{
    public string FormatEnglish(Func<string?, string>? formatUser = null)
    {
        var primary = formatUser?.Invoke(PrimaryUserId) ?? PrimaryUserId ?? string.Empty;
        var secondary = formatUser?.Invoke(SecondaryUserId) ?? SecondaryUserId ?? string.Empty;
        return Code switch
        {
            AcousticDiagnosticWarningCode.InsufficientDevices =>
                "Fewer than 2 devices are currently active in this physical room.",
            AcousticDiagnosticWarningCode.LowVocalActivity =>
                $"Low vocal activity detected ({MetricValue:F2}s of speech across room) — speak a full sentence for reliable calibration (short coughs or brief noises are ignored).",
            AcousticDiagnosticWarningCode.InputClipping =>
                $"Input clipping detected on {primary}'s microphone (Peak={MetricValue:F1} dBFS, ClippedSamples={IntValue}) — non-linear mic clipping distorts waveforms and degrades echo cancellation; lower hardware microphone boost.",
            AcousticDiagnosticWarningCode.DirectionUncalibrated =>
                $"Direction from {primary} -> roommates has not been directly calibrated yet (have {primary} speak a short phrase).",
            AcousticDiagnosticWarningCode.TargetMicAgcBoost =>
                $"Target mic {primary} applies hardware/AGC gain boost (+{MetricValue:F1} dB relative to {secondary}) — far-field room speech is amplified by {primary}'s device.",
            AcousticDiagnosticWarningCode.HighAcousticBleed =>
                $"High acoustic bleed ({MetricValue:F1} dB) from {primary} into {secondary}'s mic — consider moving microphones further apart or lowering mic gain.",
            AcousticDiagnosticWarningCode.LargeNegativeLatency =>
                $"Large negative latency offset ({MetricValue:F1} ms) detected from {primary} -> {secondary} (capture/filter pipeline delay on {primary}; adaptive lookahead at {IntValue} ms).",
            AcousticDiagnosticWarningCode.NotAuthorized =>
                "Not authorized to inspect diagnostics for this physical room.",
            AcousticDiagnosticWarningCode.InsufficientEnrolledDevices =>
                "Need at least 2 enrolled devices connected to the same voice channel in this Physical Room for server-side isolation DSP to activate.",
            AcousticDiagnosticWarningCode.WaitingForAudioFrames =>
                "Waiting for live audio frames from connected room devices.",
            _ => Code.ToString()
        };
    }
}

/// <summary>
/// Complete diagnostic snapshot for a physical voice room at a point in time or over a capture window.
/// </summary>
public sealed record PhysicalRoomDiagnosticSnapshot(
    DateTime CapturedAtUtc,
    double CaptureDurationSeconds,
    int SampleRate,
    IReadOnlyList<ParticipantRoomDspTelemetry> Participants,
    IReadOnlyList<PairwiseAcousticCalibration> Calibrations,
    IReadOnlyList<BidirectionalAcousticDecomposition> Decompositions,
    IReadOnlyList<AcousticTimelineBucket> TimelineBuckets,
    IReadOnlyList<AcousticRoomDiagnosticWarning> Warnings);

/// <summary>
/// Quantitative benchmark result for a simulated scenario in automated evaluation tests.
/// </summary>
public sealed record AcousticBenchmarkScenarioResult(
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
