using System;
using System.Collections.Generic;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public interface IAssetReferenceFieldProvider
    {
        string Id { get; }
        bool Available { get; }
        string UnavailableReason { get; }
        bool Accepts(UnityEngine.Object asset);
        IEnumerable<string> Properties(Component component);
    }
    public static class AssetReferenceFieldProviders
    {
        private static readonly Dictionary<string, IAssetReferenceFieldProvider> Providers = new Dictionary<string, IAssetReferenceFieldProvider>(StringComparer.Ordinal);
        public static void Register(IAssetReferenceFieldProvider provider)
        {
            if (provider == null || string.IsNullOrWhiteSpace(provider.Id)) throw new ArgumentException("Explicit reference field provider required.");
            if (Providers.ContainsKey(provider.Id)) throw new InvalidOperationException("Reference field provider already registered: " + provider.Id);
            Providers.Add(provider.Id, provider);
        }
        public static IAssetReferenceFieldProvider Get(string id) => !string.IsNullOrEmpty(id) && Providers.TryGetValue(id, out var provider) ? provider : throw new ArgumentException("reference_adapter_not_registered: " + id);
    }
}
