using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public enum AssetKindCategory
    {
        Other,
        Container,
        TwoD,
        ThreeD,
        Animation,
        AudioVideo,
        Code,
        Data
    }

    public enum AssetKind
    {
        Other,
        Folder,
        Scene,
        Prefab,
        Material,
        Shader,
        Texture,
        Sprite,
        SpriteAtlas,
        Model,
        Mesh,
        AnimationClip,
        AnimatorController,
        Timeline,
        AudioClip,
        VideoClip,
        Font,
        Script,
        AssemblyDefinition,
        ScriptableObject,
        Json,
        Xml,
        Csv,
        Text,
        Data,
        PackageManifest
    }

    public readonly struct AssetKindInfo
    {
        public readonly AssetKind Kind;
        public readonly AssetKindCategory Category;
        public readonly string DisplayName;
        public readonly string EnglishName;
        public readonly string IconName;
        public readonly Color Color;

        public AssetKindInfo(AssetKind kind, AssetKindCategory category, string displayName,
            string englishName, string iconName, Color color)
        {
            Kind = kind;
            Category = category;
            DisplayName = displayName;
            EnglishName = englishName;
            IconName = iconName;
            Color = color;
        }
    }

    /// <summary>
    /// AssetProbe 的统一资源类型目录，负责类型识别、显示信息和分组。
    /// </summary>
    public static class AssetKindCatalog
    {
        private static readonly Dictionary<string, AssetKind> ExtensionKinds =
            new Dictionary<string, AssetKind>(StringComparer.OrdinalIgnoreCase)
            {
                { ".unity", AssetKind.Scene },
                { ".prefab", AssetKind.Prefab },
                { ".mat", AssetKind.Material },
                { ".shader", AssetKind.Shader },
                { ".compute", AssetKind.Shader },
                { ".shadergraph", AssetKind.Shader },
                { ".png", AssetKind.Texture },
                { ".jpg", AssetKind.Texture },
                { ".jpeg", AssetKind.Texture },
                { ".tga", AssetKind.Texture },
                { ".psd", AssetKind.Texture },
                { ".exr", AssetKind.Texture },
                { ".hdr", AssetKind.Texture },
                { ".spriteatlas", AssetKind.SpriteAtlas },
                { ".spriteatlasv2", AssetKind.SpriteAtlas },
                { ".fbx", AssetKind.Model },
                { ".obj", AssetKind.Model },
                { ".dae", AssetKind.Model },
                { ".3ds", AssetKind.Model },
                { ".blend", AssetKind.Model },
                { ".anim", AssetKind.AnimationClip },
                { ".controller", AssetKind.AnimatorController },
                { ".overridecontroller", AssetKind.AnimatorController },
                { ".playable", AssetKind.Timeline },
                { ".wav", AssetKind.AudioClip },
                { ".mp3", AssetKind.AudioClip },
                { ".ogg", AssetKind.AudioClip },
                { ".aiff", AssetKind.AudioClip },
                { ".mp4", AssetKind.VideoClip },
                { ".mov", AssetKind.VideoClip },
                { ".webm", AssetKind.VideoClip },
                { ".ttf", AssetKind.Font },
                { ".otf", AssetKind.Font },
                { ".cs", AssetKind.Script },
                { ".js", AssetKind.Script },
                { ".boo", AssetKind.Script },
                { ".asmdef", AssetKind.AssemblyDefinition },
                { ".asmref", AssetKind.AssemblyDefinition },
                { ".json", AssetKind.Json },
                { ".xml", AssetKind.Xml },
                { ".csv", AssetKind.Csv },
                { ".txt", AssetKind.Text },
                { ".md", AssetKind.Text },
                { ".yaml", AssetKind.Data },
                { ".yml", AssetKind.Data }
            };

        public static AssetKind GetKind(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return AssetKind.Other;
            if (AssetDatabase.IsValidFolder(assetPath)) return AssetKind.Folder;
            if (string.Equals(Path.GetFileName(assetPath), "package.json", StringComparison.OrdinalIgnoreCase))
            {
                return AssetKind.PackageManifest;
            }

            string extension = Path.GetExtension(assetPath);
            if (ExtensionKinds.TryGetValue(extension, out AssetKind extensionKind))
            {
                if (extensionKind == AssetKind.Texture && AssetImporter.GetAtPath(assetPath) is TextureImporter textureImporter &&
                    textureImporter.textureType == TextureImporterType.Sprite)
                {
                    return AssetKind.Sprite;
                }
                return extensionKind;
            }

            Type type = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
            if (type == null) return AssetKind.Other;
            if (typeof(ScriptableObject).IsAssignableFrom(type)) return AssetKind.ScriptableObject;
            if (typeof(Mesh).IsAssignableFrom(type)) return AssetKind.Mesh;
            if (typeof(Sprite).IsAssignableFrom(type)) return AssetKind.Sprite;
            if (typeof(Texture).IsAssignableFrom(type)) return AssetKind.Texture;
            if (typeof(Material).IsAssignableFrom(type)) return AssetKind.Material;
            if (typeof(AudioClip).IsAssignableFrom(type)) return AssetKind.AudioClip;
            if (typeof(AnimationClip).IsAssignableFrom(type)) return AssetKind.AnimationClip;
            return AssetKind.Other;
        }

        public static AssetKindInfo GetInfo(string assetPath)
        {
            return GetInfo(GetKind(assetPath));
        }

        public static AssetKindInfo GetInfo(AssetKind kind)
        {
            switch (kind)
            {
                case AssetKind.Folder: return Info(kind, AssetKindCategory.Container, "文件夹", "Folder", "Folder Icon", C(0.84f, 0.67f, 0.23f));
                case AssetKind.Scene: return Info(kind, AssetKindCategory.Container, "场景", "Scene", "SceneAsset Icon", C(0.36f, 0.67f, 0.94f));
                case AssetKind.Prefab: return Info(kind, AssetKindCategory.Container, "Prefab", "Prefab", "Prefab Icon", C(0.37f, 0.62f, 0.95f));
                case AssetKind.Material: return Info(kind, AssetKindCategory.ThreeD, "材质", "Material", "Material Icon", C(0.64f, 0.48f, 0.86f));
                case AssetKind.Shader: return Info(kind, AssetKindCategory.Code, "Shader", "Shader", "Shader Icon", C(0.72f, 0.43f, 0.88f));
                case AssetKind.Texture: return Info(kind, AssetKindCategory.TwoD, "纹理", "Texture", "Texture Icon", C(0.44f, 0.78f, 0.48f));
                case AssetKind.Sprite: return Info(kind, AssetKindCategory.TwoD, "Sprite", "Sprite", "Sprite Icon", C(0.43f, 0.82f, 0.62f));
                case AssetKind.SpriteAtlas: return Info(kind, AssetKindCategory.TwoD, "Sprite Atlas", "Sprite Atlas", "SpriteAtlas Icon", C(0.33f, 0.72f, 0.66f));
                case AssetKind.Model: return Info(kind, AssetKindCategory.ThreeD, "模型", "Model", "Mesh Icon", C(0.82f, 0.64f, 0.42f));
                case AssetKind.Mesh: return Info(kind, AssetKindCategory.ThreeD, "Mesh", "Mesh", "Mesh Icon", C(0.83f, 0.58f, 0.40f));
                case AssetKind.AnimationClip: return Info(kind, AssetKindCategory.Animation, "动画片段", "Animation Clip", "AnimationClip Icon", C(0.89f, 0.50f, 0.42f));
                case AssetKind.AnimatorController: return Info(kind, AssetKindCategory.Animation, "动画控制器", "Animator Controller", "AnimatorController Icon", C(0.90f, 0.45f, 0.47f));
                case AssetKind.Timeline: return Info(kind, AssetKindCategory.Animation, "Timeline", "Timeline", "TimelineAsset Icon", C(0.88f, 0.55f, 0.35f));
                case AssetKind.AudioClip: return Info(kind, AssetKindCategory.AudioVideo, "音频", "Audio", "AudioClip Icon", C(0.43f, 0.76f, 0.90f));
                case AssetKind.VideoClip: return Info(kind, AssetKindCategory.AudioVideo, "视频", "Video", "VideoClip Icon", C(0.35f, 0.64f, 0.86f));
                case AssetKind.Font: return Info(kind, AssetKindCategory.TwoD, "字体", "Font", "Font Icon", C(0.74f, 0.74f, 0.74f));
                case AssetKind.Script: return Info(kind, AssetKindCategory.Code, "C#脚本", "Script", "cs Script Icon", C(0.45f, 0.78f, 0.65f));
                case AssetKind.AssemblyDefinition: return Info(kind, AssetKindCategory.Code, "程序集定义", "Assembly Definition", "AssemblyDefinitionAsset Icon", C(0.55f, 0.70f, 0.84f));
                case AssetKind.ScriptableObject: return Info(kind, AssetKindCategory.Data, "ScriptableObject", "ScriptableObject", "ScriptableObject Icon", C(0.61f, 0.72f, 0.88f));
                case AssetKind.Json: return Info(kind, AssetKindCategory.Data, "JSON", "JSON", "TextAsset Icon", C(0.78f, 0.72f, 0.43f));
                case AssetKind.Xml: return Info(kind, AssetKindCategory.Data, "XML", "XML", "TextAsset Icon", C(0.76f, 0.68f, 0.42f));
                case AssetKind.Csv: return Info(kind, AssetKindCategory.Data, "CSV", "CSV", "TextAsset Icon", C(0.45f, 0.72f, 0.47f));
                case AssetKind.Text: return Info(kind, AssetKindCategory.Data, "文本", "Text", "TextAsset Icon", C(0.70f, 0.70f, 0.70f));
                case AssetKind.Data: return Info(kind, AssetKindCategory.Data, "数据", "Data", "TextAsset Icon", C(0.64f, 0.70f, 0.52f));
                case AssetKind.PackageManifest: return Info(kind, AssetKindCategory.Data, "Package清单", "Package Manifest", "Package Manager", C(0.42f, 0.68f, 0.86f));
                default: return Info(AssetKind.Other, AssetKindCategory.Other, "其他", "Other", "DefaultAsset Icon", C(0.62f, 0.62f, 0.62f));
            }
        }

        public static IReadOnlyList<string> GetExtensions(AssetKind kind)
        {
            if (kind == AssetKind.Sprite)
            {
                return ExtensionKinds.Where(pair => pair.Value == AssetKind.Texture)
                    .Select(pair => pair.Key).OrderBy(value => value).ToArray();
            }
            return ExtensionKinds.Where(pair => pair.Value == kind).Select(pair => pair.Key).OrderBy(value => value).ToArray();
        }

        public static Dictionary<AssetKind, List<string>> GroupByKind(IEnumerable<string> assetPaths)
        {
            var groups = new Dictionary<AssetKind, List<string>>();
            if (assetPaths == null) return groups;
            foreach (string path in assetPaths)
            {
                AssetKind kind = GetKind(path);
                if (!groups.TryGetValue(kind, out List<string> items))
                {
                    items = new List<string>();
                    groups.Add(kind, items);
                }
                items.Add(path);
            }
            return groups;
        }

        public static Texture GetIcon(string assetPath)
        {
            return EditorGUIUtility.IconContent(GetInfo(assetPath).IconName).image;
        }

        private static AssetKindInfo Info(AssetKind kind, AssetKindCategory category, string displayName,
            string englishName, string iconName, Color color)
        {
            return new AssetKindInfo(kind, category, displayName, englishName, iconName, color);
        }

        private static Color C(float r, float g, float b)
        {
            return new Color(r, g, b, 1f);
        }
    }
}
