using System.Text.Json.Serialization;

namespace NetGuardian.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ObservationState>))]
public enum ObservationState { Healthy, Offline, Unknown, Boundary }

/// <summary>实际探测的覆盖依据；相邻点仅在同一监控会话和允许间隔内有效。</summary>
public sealed record NetworkObservation(string Id, string Session, DateTimeOffset At, ObservationState State, int MaxSilenceSeconds);
