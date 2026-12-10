// CrowdSchedulerEditor.cs: scenario dropdown for CrowdScheduler. New JSON
// files in Assets/SRACE/Scenarios show up automatically.

using System.Linq;
using UnityEditor;
using UnityEngine;
using SRACE.Crowd;

namespace SRACE.EditorTools
{
    [CustomEditor(typeof(CrowdScheduler))]
    public class CrowdSchedulerEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            var scheduler = (CrowdScheduler)target;

            var found = CrowdWorldBuilder.FindScenarioAssets();

            if (!found.SequenceEqual(scheduler.scenarios ?? new TextAsset[0]))
            {
                Undo.RecordObject(scheduler, "Refresh scenarios");
                scheduler.scenarios = found;
                EditorUtility.SetDirty(scheduler);
            }

            if (found.Length > 0)
            {
                var names = found.Select(s => s.name).ToArray();
                int index = Mathf.Clamp(scheduler.scenarioIndex, 0, names.Length - 1);
                int chosen = EditorGUILayout.Popup("Scenario", index, names);

                if (chosen != scheduler.scenarioIndex)
                {
                    Undo.RecordObject(scheduler, "Choose scenario");
                    scheduler.scenarioIndex = chosen;
                    EditorUtility.SetDirty(scheduler);
                }
            }
            else
            {
                EditorGUILayout.HelpBox("No scenario JSON files in " + CrowdWorldBuilder.ScenarioDir, MessageType.Warning);
            }

            if (Application.isPlaying)
            {
                EditorGUILayout.LabelField("Running",
                    scheduler.Started
                        ? $"{scheduler.Current?.name} seed {scheduler.Seed}, t {scheduler.CrowdTime:F0} s"
                        : "waiting for backend clock");

                if (GUILayout.Button("Restart scenario (N)"))
                    scheduler.Restart("Inspector button");
            }

            EditorGUILayout.Space();
            DrawDefaultInspector();
        }
    }
}
