using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private readonly Dictionary<string, FlowPreparedCSharpSource> _preparedCSharpSources = new(StringComparer.Ordinal);
        internal Func<FlowSourceValidationRequest, FlowRunnerExecutionPolicy, CancellationToken, Task<FlowSourceValidationResult>> ValidateCatalogFile =
            FlowExecutionService.ValidateFlowSourceForRunnerAsync;

        private static string CatalogSelectionId(FlowSourceSelectionSummary row) => row.catalogKey ?? row.selectionId ?? "";

        private async Task PrepareSelectedCSharpSourcesAsync(CancellationTokenSource owner, CatalogRunTarget[] targets)
        {
            var selected = targets.Select(target => target.File).Where(file => file.csharpSource != null).ToArray();
            foreach (var file in selected)
            {
                owner.Token.ThrowIfCancellationRequested();
                _sourceProgress = "正在生成 C# 计划：" + file.csharpSource.displayName; Repaint();
                var prepared = await FlowExecutionService.PrepareCSharpFlowSourceAsync(file.csharpSource, owner.Token);
                if (!ReferenceEquals(_sourceCatalogCts, owner) || this == null) return;
                _preparedCSharpSources[file.sourcePath] = prepared;
                int index = _sourceFiles.FindIndex(current => current.sourcePath == file.sourcePath);
                if (index >= 0) { _catalogTrees.Remove(_sourceFiles[index]); _sourceFiles[index] = PreparedCSharpPresentation(prepared.Catalog); }

            }
            if (selected.Length > 0) PruneCatalogSelection();
        }

        internal static FlowSourceCatalogFile PreparedCSharpPresentation(FlowSourceCatalogFile catalog)
        {
            if (catalog.preview == null) return catalog;
            // Generated plans use the same stable presentation keys as reopened snapshots.
            var presentation = FlowExecutionService.PresentationFile(catalog.sourcePath, catalog.preview);
            presentation.sourceFormat = catalog.sourceFormat;
            presentation.csharpSource = catalog.csharpSource;
            return presentation;
        }

        private async Task<FlowSourceValidationResult> ValidateCatalogSelectionAsync(CancellationToken token, CatalogRunTarget[] targets,
            FlowRunnerExecutionPolicy policy, Action<IReadOnlyList<FlowSourceValidationResult>> captureSources = null, string journalId = null)
        {
            var results = new List<FlowSourceValidationResult>();
            foreach (var target in targets)
            {
                var file = target.File;
                if (journalId != null) FlowJournal.Record(journalId, "validation.started", "来源=" + file.sourcePath);
                if (file.csharpSource == null)
                {
                    results.Add(await ValidateCatalogFile(new FlowSourceValidationRequest {
                        sourcePath = file.sourcePath, sourceFormat = file.sourceFormat, selectionIds = target.SelectionIds
                    }, policy, token));
                    if (journalId != null) FlowJournal.Validation(journalId, results[results.Count - 1]);
                    continue;
                }
                if (!_preparedCSharpSources.TryGetValue(file.sourcePath, out var prepared))
                    throw new InvalidOperationException("C# Flow source has no prepared snapshot: " + file.sourcePath);
                // Preserve document order, including any vanished selections so validation rejects them explicitly.
                results.Add(await FlowExecutionService.ValidatePreparedCSharpFlowSourceForRunnerAsync(prepared,
                    target.SelectionIds, policy, token));
                if (journalId != null) FlowJournal.Validation(journalId, results[results.Count - 1]);
            }
            token.ThrowIfCancellationRequested();
            var combined = await FlowExecutionService.ValidateFlowSourceResultsAsync(results, token);
            if (combined.ok) captureSources?.Invoke(results);
            return combined;
        }

        private void ConsumeSelectedCSharpSnapshots(CatalogRunTarget[] targets)
        {
            foreach (var file in targets.Select(target => target.File).Where(file => file.csharpSource != null))
                _preparedCSharpSources.Remove(file.sourcePath);
        }
    }
}
