using System;
using System.Collections.Generic;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {
        private const double kRepeatedLogWindowSeconds = 60.0;
        private const int kMaxTrackedLogMessages = 64;

        private sealed class RepeatedLogMessage
        {
            internal DateTime LastWritten;
            internal int Suppressed;
        }

        private static readonly Dictionary<string, RepeatedLogMessage> s_RepeatedLogMessages = new(StringComparer.Ordinal);

        private static void SafeLogInfo(
            string message)
        {
            // Diagnostic/info logging is optional and disabled by default.
            if (!Mod.DiagnosticLoggingEnabled)
            {
                return;
            }

            Mod.LogDiagnosticInfo(message);
        }

        private static void SafeLogWarn(
            string message)
        {
            try
            {
                // Warnings are never hidden by the diagnostic switch.
                if (ShouldWriteRepeatedMessage(ref message)) Mod.Log?.Warn(message);
            }
            catch (Exception)
            {
                // Logging must never affect gameplay.
            }
        }

        private static void SafeLogError(
            string message)
        {
            try
            {
                // Errors are never hidden by the diagnostic switch.
                if (ShouldWriteRepeatedMessage(ref message)) Mod.Log?.Error(message);
            }
            catch (Exception)
            {
                // Logging must never affect gameplay.
            }
        }

        // An identical message is written once per window; repeats are counted and summarized.
        private static bool ShouldWriteRepeatedMessage(ref string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return true;
            }

            DateTime now = DateTime.UtcNow;
            if (s_RepeatedLogMessages.TryGetValue(message, out RepeatedLogMessage record))
            {
                if ((now - record.LastWritten).TotalSeconds < kRepeatedLogWindowSeconds)
                {
                    record.Suppressed++;
                    return false;
                }

                int suppressed = record.Suppressed;
                record.LastWritten = now;
                record.Suppressed = 0;
                if (suppressed > 0)
                {
                    message = $"(repeated {suppressed + 1}x since the last report, full text below) {message}";
                }

                return true;
            }

            if (s_RepeatedLogMessages.Count >= kMaxTrackedLogMessages)
            {
                s_RepeatedLogMessages.Clear();
            }

            s_RepeatedLogMessages.Add(message, new RepeatedLogMessage { LastWritten = now });
            return true;
        }
    }
}
