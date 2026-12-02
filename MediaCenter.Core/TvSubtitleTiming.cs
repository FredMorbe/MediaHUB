namespace MediaCenter.Core;

/// <summary>Zeitversatz der Untertitel für die Fernseh-App: Die App bekommt den WebVTT-Text schon verschoben, ExoPlayer kennt keinen Versatz.</summary>
public static class TvSubtitleTiming
{
    /// <summary>
    /// Wie weit <see cref="WebVtt.Format"/> die Zeiten nach vorn rücken muss: <paramref name="startSeconds"/> ist der Anfang des Stroms in der Datei
    /// (Umwandlung ab einer Stelle), <paramref name="delaySeconds"/> der Zeitversatz des Videos (positiv = Untertitel später).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Der Zeitversatz liegt außerhalb von ±<see cref="SubtitleAdjustment.MaxDelaySeconds"/> (nie still klemmen).</exception>
    public static double ShiftFor(double startSeconds, double delaySeconds)
    {
        new SubtitleAdjustment(DelaySeconds: delaySeconds).Validated();
        return startSeconds - delaySeconds;
    }
}
