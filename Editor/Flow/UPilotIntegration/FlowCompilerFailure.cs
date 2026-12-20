using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CodingRiver.UPilot.Flow
{
    internal static class FlowCompilerFailure
    {
        private const int MaxErrors = 5, MaxMessage = 512;
        private static readonly Regex CompilerCode = new Regex(@"(?:^|\berror\s+)([A-Z]+\d+)\s*:",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        internal static FlowSourceCompileDiagnostic Capture(UStatusSnapshot state, CompileErrorsPayload compile, FlowSourcePaths paths = null)
        {
            if (state == null || !state.scriptCompilationFailed || string.IsNullOrEmpty(state.failedCompileCycleId)
                || state.failedCompileCycleId != state.compileCycleId) return null;

            var diagnostic = new FlowSourceCompileDiagnostic { unityCompileCycleId = state.failedCompileCycleId,
                unavailableReason = FlowSourceCompileDiagnostic.DetailsUnavailable };
            var evidence = compile?.compileEvidence;
            if (evidence == null || compile.unityCompileCycleId != diagnostic.unityCompileCycleId
                || state.processId <= 0 || state.processId != evidence.processId || state.processCreatedAt <= 0
                || state.processCreatedAt != evidence.processCreatedAt || string.IsNullOrEmpty(evidence.projectPath)
                || !string.Equals(evidence.projectPath, state.projectPath, Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || string.IsNullOrEmpty(compile.compileOperationId) || compile.compileOperationId != evidence.compileOperationId)
                return diagnostic;

            diagnostic.compileOperationId = compile.compileOperationId;
            if (!compile.terminal || !compile.errorsVerified || !evidence.persistenceVerified || compile.phase != "failed"
                || compile.errors == null || compile.total != compile.errors.Count) return diagnostic;

            var errors = compile.errors.Where(item => item != null && item.severity == "error");
            paths ??= FlowSourcePaths.Capture();
            diagnostic.hasErrorCount = true;
            diagnostic.errorCount = errors.Count();
            diagnostic.errorsTruncated = diagnostic.errorCount > MaxErrors;
            diagnostic.errors = errors.Take(MaxErrors).Select(item => Preview(item, paths)).ToArray();
            diagnostic.unavailableReason = null;
            return diagnostic;
        }

        private static FlowSourceCompilerError Preview(CompileErrorItemPayload item, FlowSourcePaths paths)
        {
            string file = paths.CompilerFile(item.file);
            string message = item.message ?? "";
            if (!string.IsNullOrEmpty(file) && !string.IsNullOrEmpty(item.file))
                message = message.Replace(item.file, file).Replace(item.file.Replace('\\', '/'), file);
            var code = CompilerCode.Match(message);
            int end = 0;
            for (int chars = 0; end < message.Length && chars < MaxMessage; chars++)
                end += char.IsSurrogatePair(message, end) ? 2 : 1;
            return new FlowSourceCompilerError { code = code.Success ? code.Groups[1].Value : null, file = file,
                line = item.line, column = item.column, message = message.Substring(0, end), messageTruncated = end < message.Length };
        }
    }
}
