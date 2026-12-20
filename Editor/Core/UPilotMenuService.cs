// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class MenuExecuteMessage   { public MenuExecutePayload payload; }
    [Serializable] public class MenuExecutePayload   { public string menuPath = ""; public ExpectedModalPayload expectedModal; }

    [Serializable]
    public class MenuExecuteResultPayload
    {
        public string menuPath;
        public bool   executed;
    }

    [Serializable]
    public class MenuItemInfoPayload
    {
        public string menuPath;
    }

    [Serializable]
    public class MenuListResultPayload
    {
        public List<MenuItemInfoPayload> items = new List<MenuItemInfoPayload>();
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public class UPilotMenuService
    {
        private readonly UPilotBridge _bridge;

        public UPilotMenuService(UPilotBridge bridge) { _bridge = bridge; }

        public void RegisterCommands()
        {
            _bridge.Router.Register("menu.execute", HandleExecuteAsync);
            _bridge.Router.Register("menu.list",    HandleListAsync);
        }

        // ── menu.execute ────────────────────────────────────────────────────────

        /// <summary>Executes one menu action on the main thread. Callers own modal observation and effect verification.</summary>
        public static MenuExecuteResultPayload ExecuteMenu(string menuPath)
        {
            return new MenuExecuteResultPayload
            {
                menuPath = menuPath,
                executed = EditorApplication.ExecuteMenuItem(menuPath),
            };
        }

        private async Task HandleExecuteAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<MenuExecuteMessage>(json);
            var p   = msg?.payload ?? new MenuExecutePayload();

            if (string.IsNullOrEmpty(p.menuPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "menuPath is required.", token, "menu.execute");
                return;
            }

            try
            {
                var payload = await UPilotModalObserver.RunAsync(_bridge, id,
                    () => ExecuteMenu(p.menuPath), p.expectedModal);
                // RunAsync returns either a receipt or a pending modal as object.
                // Preserve the concrete type; JsonUtility serializes object payloads as {}.
                if (payload is MenuExecuteResultPayload receipt)
                    await _bridge.SendResultAsync(id, "menu.execute", receipt, token);
                else if (payload is ModalObservationPayload modal)
                    await _bridge.SendResultAsync(id, "menu.execute", modal, token);
                else
                    throw new InvalidOperationException("Unexpected menu observation result type.");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "MENU_EXECUTE_FAILED", ex.Message, token, "menu.execute", errorDetail: null, exception: ex);
            }
        }

        // ── menu.list ───────────────────────────────────────────────────────────

        private async Task HandleListAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<MenuListResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = new MenuListResultPayload();
                    var collected = new HashSet<string>();

                    // Scan all loaded assemblies for [MenuItem] attributes
                    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            foreach (var type in assembly.GetTypes())
                            {
                                foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                                {
                                    var attrs = method.GetCustomAttributes(typeof(MenuItem), false);
                                    foreach (MenuItem attr in attrs)
                                    {
                                        if (!string.IsNullOrEmpty(attr.menuItem) && collected.Add(attr.menuItem))
                                        {
                                            // Skip validation methods (they have same path but bool return)
                                            if (attr.validate) continue;

                                            result.items.Add(new MenuItemInfoPayload
                                            {
                                                menuPath = attr.menuItem,
                                            });
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Skip assemblies that fail reflection
                        }
                    }

                    tcs.SetResult(result);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "menu.list", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "MENU_LIST_FAILED", ex.Message, token, "menu.list", errorDetail: null, exception: ex);
            }
        }
    }
}
