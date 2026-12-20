using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace CodingRiver.UPilot.AssetProbe
{
    [Serializable] public sealed class AssetTilemapCell { public int x, y, z; }
    [Serializable] public sealed class TilemapReplaceTarget { public string objectId; public AssetTilemapCell[] cells; }
    [Serializable] public sealed class TilemapReplaceParameters { public TilemapReplaceTarget[] targets; public AssetReferenceMapping[] mappings; }

    [InitializeOnLoad]
    public sealed class TilemapReplaceAdapter : IAssetOperationAdapter
    {
        private sealed class Cell
        {
            internal string ObjectId, ItemId;
            internal Vector3Int Position;
            internal AssetObjectReference Before, After;
            internal Matrix4x4 Transform;
            internal Color Color;
            internal TileFlags Flags;
        }
        private sealed class Plan
        {
            internal readonly List<Cell> Cells = new List<Cell>();
            internal string[] ReferencePaths;
            internal Dictionary<string, string> Baseline;
        }
        static TilemapReplaceAdapter() => AssetOperationService.Register(new TilemapReplaceAdapter());
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor {
            id = "tilemap_replace", label = "Tilemap 指定格子引用替换", kind = "write", available = true,
            previewRequired = true, schema = AssetExecutionJson.Schema<TilemapReplaceParameters>(), parameterType = typeof(TilemapReplaceParameters).AssemblyQualifiedName,
            dependencies = new[] { "com.unity.modules.tilemap" },
            targets = "已保存且已打开 Scene 中的明确 Tilemap / cells",
            effects = "仅替换所选格子的 Tile 引用，保留颜色、变换及 flags；内存 Undo，不保存场景",
            limitation = "不修改共享 Tile 资产；Tile 回调影响覆盖未知；失败停止，无自动撤销。" };

        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var request = AssetExecutionJson.Read<TilemapReplaceParameters>(parametersJson);
            if (request?.targets == null || request.targets.Length == 0) throw new ArgumentException("tilemap_targets_required");
            var mapping = SpecializedReferenceUtility.Mapping<TileBase>(request.mappings);
            var plan = new Plan { ReferencePaths = SpecializedReferenceUtility.ReferencePaths(request.mappings) };
            var beforeHash = AssetOperationAssets.HashAsync(plan.ReferencePaths); context.WaitFor(beforeHash); yield return null;
            plan.Baseline = beforeHash.GetAwaiter().GetResult();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var objects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in request.targets)
            {
                context.Boundary();
                var tilemap = Resolve(target?.objectId);
                if (!objects.Add(target.objectId)) throw new ArgumentException("duplicate_tilemap_target: " + target.objectId);
                RequireDocument(tilemap);
                if (target.cells == null || target.cells.Length == 0) throw new ArgumentException("tilemap_cells_required");
                foreach (var cell in target.cells)
                {
                    context.Boundary();
                    if (cell == null) throw new ArgumentException("tilemap_cell_required");
                    var position = new Vector3Int(cell.x, cell.y, cell.z);
                    string key = target.objectId + "|" + position.x + "," + position.y + "," + position.z;
                    if (!seen.Add(key)) throw new ArgumentException("duplicate_tilemap_cell: " + key);
                    var tile = tilemap.GetTile(position);
                    if (tile == null || !mapping.TryGetValue(AssetOperationAssets.ReferenceKey(tile), out var replacement)) { yield return null; continue; }
                    if (AssetOperationAssets.ReferenceKey(tile) == replacement.guid + ":" + replacement.localFileId) { yield return null; continue; }
                    plan.Cells.Add(new Cell { ObjectId = target.objectId, ItemId = key, Position = position,
                        Before = AssetOperationAssets.Reference(tile), After = replacement,
                        Color = tilemap.GetColor(position), Transform = tilemap.GetTransformMatrix(position), Flags = tilemap.GetTileFlags(position) });
                    context.AddItem(new AssetOperationItem { itemId = key, objectId = target.objectId, assetPath = tilemap.gameObject.scene.path,
                        componentType = typeof(Tilemap).FullName, propertyPath = "tile[" + position + "]",
                        beforeJson = JsonUtility.ToJson(AssetOperationAssets.Reference(tile)), afterJson = JsonUtility.ToJson(replacement), reason = "内存修改；场景保存须单独执行。" });
                    yield return null;
                }
            }
            var afterHash = AssetOperationAssets.HashAsync(plan.ReferencePaths); context.WaitFor(afterHash); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, afterHash.GetAwaiter().GetResult());
            context.CompletePreview(plan);
        }

        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            var rows = context.Items.ToDictionary(item => item.itemId, StringComparer.Ordinal);
            var hash = AssetOperationAssets.HashAsync(plan.ReferencePaths); context.WaitFor(hash); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, hash.GetAwaiter().GetResult());
            foreach (var cell in plan.Cells) RequireBefore(cell, Resolve(cell.ObjectId));
            context.Boundary();
            Undo.IncrementCurrentGroup(); int undo = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("AssetProbe Tile 引用替换");
            try
            {
                foreach (var group in plan.Cells.GroupBy(cell => cell.ObjectId))
                {
                    var tilemap = Resolve(group.Key); RequireDocument(tilemap);
                    Undo.RegisterCompleteObjectUndo(tilemap, "AssetProbe Tile 引用替换");
                    foreach (var cell in group)
                    {
                        context.Boundary(); tilemap = Resolve(cell.ObjectId); RequireBefore(cell, tilemap); RequireDocument(tilemap);
                        context.CurrentPath = tilemap.gameObject.scene.path;
                        var replacement = AssetOperationAssets.Resolve(cell.After) as TileBase;
                        if (!replacement) throw new InvalidOperationException("tile_asset_changed");
                        context.MarkEffectDispatched();
                        tilemap.SetTile(cell.Position, replacement);
                        tilemap.SetTileFlags(cell.Position, TileFlags.None);
                        tilemap.SetColor(cell.Position, cell.Color);
                        tilemap.SetTransformMatrix(cell.Position, cell.Transform);
                        tilemap.SetTileFlags(cell.Position, cell.Flags);
                        if (AssetOperationAssets.ReferenceKey(tilemap.GetTile(cell.Position)) != cell.After.guid + ":" + cell.After.localFileId ||
                            tilemap.GetColor(cell.Position) != cell.Color || tilemap.GetTransformMatrix(cell.Position) != cell.Transform || tilemap.GetTileFlags(cell.Position) != cell.Flags)
                            throw new InvalidOperationException("tilemap_verification_failed: " + cell.ItemId);
                        rows[cell.ItemId].status = "verified";
                        context.MarkVerified(); context.MarkEffectsVerified();
                        yield return null;
                    }
                }
            }
            finally { context.ReleaseOwned(() => { if (Undo.GetCurrentGroup() == undo) Undo.CollapseUndoOperations(undo); }); }
        }

        private static Tilemap Resolve(string id) => AssetOperationAssets.ResolveSavedSceneObject(id) as Tilemap ?? throw new ArgumentException("tilemap_component_required");
        private static void RequireDocument(Tilemap tilemap)
        {
            string failure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(tilemap.gameObject.scene.path);
            if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
        }
        private static void RequireBefore(Cell cell, Tilemap tilemap)
        {
            if (AssetOperationAssets.ReferenceKey(tilemap.GetTile(cell.Position)) != cell.Before.guid + ":" + cell.Before.localFileId ||
                tilemap.GetColor(cell.Position) != cell.Color || tilemap.GetTransformMatrix(cell.Position) != cell.Transform || tilemap.GetTileFlags(cell.Position) != cell.Flags)
                throw new InvalidOperationException("tilemap_cell_changed: " + cell.ItemId);
        }
    }
}
