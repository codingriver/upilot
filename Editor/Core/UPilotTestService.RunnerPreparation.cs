using System;
using System.Reflection;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public partial class UPilotTestService
    {
        private sealed class PreparedOfficialRun
        {
            internal Type ApiType;
            internal UnityEngine.Object Api;
            internal MethodInfo Execute;
            internal object Settings;
        }
        // Shared native facade / Flow API, filter, settings and callback preparation.
        private PreparedOfficialRun PrepareOfficialRunner(string mode, TestRunPayload p,
            TestListResultPayload selection, Action checkOriginalOwner)
        {
            var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi")
                ?? throw new InvalidOperationException("TestRunnerApi not found.");
            // Use FlowYamlClient API via reflection since it's in a separate assembly
            // UnityEditor.TestTools.TestRunner.Api.TestRunnerApi
            checkOriginalOwner?.Invoke();
            var api = CreateOwnedApi(apiType);
            _activeApi = api;

            // Create filter
            var filterType = FindType("UnityEditor.TestTools.TestRunner.Api.Filter");
            if (filterType == null)
            {
                throw new Exception("Test Filter type not found.");
            }

            var filter = Activator.CreateInstance(filterType);

            // Set testMode
            var testModeEnum = FindType("UnityEditor.TestTools.TestRunner.Api.TestMode");
            if (testModeEnum != null)
            {
                var modeValue = mode == "PlayMode" ? Enum.Parse(testModeEnum, "PlayMode") : Enum.Parse(testModeEnum, "EditMode");
                var testModeField = filterType.GetField("testMode");
                if (testModeField != null)
                    testModeField.SetValue(filter, modeValue);
            }

            Array filters = selection == null ? Array.CreateInstance(filterType, 1)
                : CreateSelectionFilters(selection, filterType, testModeEnum);
            if (selection == null) filters.SetValue(filter, 0);

            // Create ExecutionSettings
            var execSettingsType = FindType("UnityEditor.TestTools.TestRunner.Api.ExecutionSettings");
            if (execSettingsType == null)
            {
                throw new Exception("ExecutionSettings type not found.");
            }

            // Unity 6000.6.0a2 removed the parameterless constructor; use the params Filter[] ctor
            object execSettings;
            var filterArrayType = filterType.MakeArrayType();
            var ctor = execSettingsType.GetConstructor(new[] { filterArrayType });
            if (ctor != null)
            {
                execSettings = ctor.Invoke(new object[] { filters });
            }
            else
            {
                // Fallback: try parameterless ctor for older Unity versions
                execSettings = Activator.CreateInstance(execSettingsType);
                var filtersField = execSettingsType.GetField("filters") ?? execSettingsType.GetField("filter");
                if (filtersField != null)
                {
                    if (filtersField.FieldType.IsArray)
                    {
                        filtersField.SetValue(execSettings, filters);
                    }
                    else
                    {
                        if (filters.Length != 1)
                            throw new InvalidOperationException("Runner cannot represent assembly-isolated filters.");
                        filtersField.SetValue(execSettings, filters.GetValue(0));
                    }
                }
                else throw new InvalidOperationException("Runner filters field is unavailable; refusing an unfiltered run.");
            }

            // Register callbacks
            var callbacksType = FindType("UnityEditor.TestTools.TestRunner.Api.ICallbacks");
            if (callbacksType != null)
            {
                var callbackInstance = CreateCallbackProxy(callbacksType);
                _activeCallback = callbackInstance; // Claim before uncertain registration.
                checkOriginalOwner?.Invoke();
                RegisterCallbacks(apiType, api, callbacksType, callbackInstance);
            }
            else
            {
                throw new Exception("Test Runner ICallbacks type not found.");
            }

            // Execute
            var executeMethod = apiType.GetMethod("Execute");
            if (executeMethod == null)
                throw new Exception("TestRunnerApi.Execute method not found.");

            return new PreparedOfficialRun { ApiType = apiType, Api = api, Execute = executeMethod, Settings = execSettings };
        }
    }
}
