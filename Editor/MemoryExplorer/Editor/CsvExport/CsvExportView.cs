//
// Heap Explorer for Unity. Copyright (c) 2019-2020 Peter Schraut (www.console-dev.de). See LICENSE.md
// https://github.com/pschraut/UnityHeapExplorer/
//
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;

namespace CodingRiver.UPilot.MemoryExplorer
{
    class CsvExportView : HeapExplorerView
    {
        string m_ExportFolder = "../export";
        string m_ExportName = "game";
        string m_Delimiter = ",";

        [InitializeOnLoadMethod]
        static void Register()
        {
            HeapExplorerWindow.Register<CsvExportView>();
        }

        public override void Awake()
        {
            base.Awake();

            this.titleContent = new GUIContent("CSV Export");
        }

        protected override void OnCreate()
        {
            base.OnCreate();

            m_ExportFolder = EditorPrefs.GetString(GetPrefsKey(() => m_ExportFolder), m_ExportFolder);
            m_ExportName = EditorPrefs.GetString(GetPrefsKey(() => m_ExportName), m_ExportName);
            m_Delimiter = EditorPrefs.GetString(GetPrefsKey(() => m_Delimiter), m_Delimiter);
        }

        protected override void OnHide()
        {
            base.OnHide();

            EditorPrefs.SetString(GetPrefsKey(() => m_ExportFolder), m_ExportFolder);
            EditorPrefs.SetString(GetPrefsKey(() => m_ExportName), m_ExportName);
            EditorPrefs.SetString(GetPrefsKey(() => m_Delimiter), m_Delimiter);
        }

        public override void OnGUI()
        {
            base.OnGUI();

            using (new EditorGUILayout.VerticalScope(HeEditorStyles.panel))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    m_ExportFolder = EditorGUILayout.TextField(new GUIContent("Export Folder", "Choose an export folder where the generated *.csv files are being saved. You can also enter a path that is relative to the project folder."), m_ExportFolder);

                    if (GUILayout.Button(new GUIContent("...", "Select export directory"), GUILayout.Width(100)))
                    {
                        var newFolder = EditorUtility.SaveFolderPanel("Select Csv export folder", m_ExportFolder, "");
                        if (!string.IsNullOrEmpty(newFolder))
                            m_ExportFolder = newFolder;
                    }
                }
                GUILayout.Space(4);

                m_ExportName = EditorGUILayout.TextField(new GUIContent("Export Name", "Choose an export prefix, that is used to save eacg *.csv file."), m_ExportName);
                GUILayout.Space(4);

                m_Delimiter = EditorGUILayout.TextField(new GUIContent("CSV Delimiter", "Choose a delimiter that is used to generate the csv data."), m_Delimiter);
                GUILayout.Space(4);
            }

            GUILayout.Space(8);

            var isExportable = true;
            if (string.IsNullOrEmpty(m_ExportFolder)) isExportable = false;
            if (string.IsNullOrEmpty(m_ExportName)) isExportable = false;
            if (string.IsNullOrEmpty(m_Delimiter)) isExportable = false;

            using (new EditorGUI.DisabledGroupScope(!isExportable))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button("Export", GUILayout.Width(100)))
                    {
                        window.ExportCsv(System.IO.Path.Combine(m_ExportFolder, m_ExportName + ".csv"), m_Delimiter);
                    }

                    if (GUILayout.Button("Open Folder", GUILayout.Width(100)))
                    {
                        EditorUtility.RevealInFinder(m_ExportFolder);
                    }
                }
            }
        }

    }
}
