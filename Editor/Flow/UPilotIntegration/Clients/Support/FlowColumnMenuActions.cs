using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public static class ColumnActionHelpers
    {
        public static Columns GetColumnsOrThrow(VisualElement element, string actionName)
        {
            switch (element)
            {
                case MultiColumnListView mclv:
                    return mclv.columns;
                case MultiColumnTreeView mctv:
                    return mctv.columns;
                default:
                    throw new UPilotFlowException(ErrorCodes.ActionTargetTypeInvalid,
                        $"Action {actionName} target is not a MultiColumnListView or MultiColumnTreeView: {element.GetType().Name}");
            }
        }

        public static Column FindColumnOrThrow(VisualElement element, Dictionary<string, string> parameters, string actionName)
        {
            Columns columns = GetColumnsOrThrow(element, actionName);
            parameters.TryGetValue("column", out string columnParam);
            parameters.TryGetValue("index", out string indexParam);

            if (string.IsNullOrWhiteSpace(columnParam) && string.IsNullOrWhiteSpace(indexParam))
            {
                throw new UPilotFlowException(ErrorCodes.ActionParameterMissing,
                    $"Action {actionName} requires 'column' (name or title) or 'index' parameter.");
            }

            if (!string.IsNullOrWhiteSpace(columnParam))
            {
                foreach (Column col in columns)
                {
                    if (col.name == columnParam || col.title == columnParam)
                    {
                        return col;
                    }
                }

                throw new UPilotFlowException(ErrorCodes.ActionOptionNotFound,
                    $"Action {actionName}: column '{columnParam}' was not found.");
            }

            if (!int.TryParse(indexParam, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
            {
                throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid,
                    $"Action {actionName}: column index '{indexParam}' is not a valid integer.");
            }

            if (idx < 0 || idx >= columns.Count)
            {
                throw new UPilotFlowException(ErrorCodes.ActionIndexOutOfRange,
                    $"Action {actionName}: column index {idx} is out of range [0,{columns.Count - 1}].");
            }

            return columns[idx];
        }
    }






}
