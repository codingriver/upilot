using UnityEngine;

namespace CodingRiver.UPilot
{
    public static partial class Logger
    {
        private static void BindPackageDiagnostics() =>
            PackageDiagnostics.Bind((source, type, message, exception) =>
            {
                switch (type)
                {
                    case LogType.Warning:
                        WriteDiagnostic(LogLevel.Warning, source, message, MinLevel, exception);
                        break;
                    case LogType.Exception:
                        WriteDiagnostic(LogLevel.Exception, source, message, MinLevel, exception);
                        break;
                    case LogType.Error:
                        ReportFailure(source, message, exception);
                        break;
                    default:
                        Log(source, message);
                        break;
                }
            });
    }
}
