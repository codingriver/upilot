using System.Collections.Generic;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public static class VisualElementQueryAdapter
    {
        public static List<VisualElement> QueryAll(VisualElement root)
        {
            var results = new List<VisualElement>();
            if (root == null)
            {
                return results;
            }

            Traverse(root, results);
            return results;
        }

        private static void Traverse(VisualElement current, List<VisualElement> results)
        {
            results.Add(current);
            for (int index = 0; index < current.childCount; index++)
            {
                Traverse(current[index], results);
            }
        }
    }
}
