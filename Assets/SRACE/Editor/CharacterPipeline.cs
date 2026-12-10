// CharacterPipeline.cs: character registry, student Animator controller and
// StudentAgent prefab.
//
// Menu  SRACE > Rebuild Characters
// Batch -executeMethod SRACE.EditorTools.CharacterPipeline.RebuildAll
//
// The registry refreshes itself after any import under Characters/ (see
// CharacterImportPostprocessor), so dropping FBX files into Characters/SetA,
// SetB (or "Set A", "Set B") or Animations is enough in the Editor.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.AI;
using SRACE.Crowd;

namespace SRACE.EditorTools
{
    public static class CharacterPipeline
    {
        public const string RegistryPath = CharacterRegistry.AssetPath;
        public const string ControllerPath = "Assets/SRACE/Characters/Student.controller";
        public const string PrefabPath = "Assets/SRACE/Prefabs/StudentAgent.prefab";

        // Animator state names and the clip (FBX file name) each plays.
        public static readonly (string state, string clipFile)[] States =
        {
            ("Walk", "Walking"),
            ("StandToSit", "Stand To Sit"),
            ("SittingIdle", "Sitting Idle"),
            ("SitToStand", "Sit To Stand")
        };

        [MenuItem("SRACE/Rebuild Characters")]
        public static void RebuildFromMenu() => RebuildAll();

        /// <summary>
        /// Reimport every character/animation FBX, re-extract textures and
        /// rebuild materials, the registry, the controller and the prefab.
        /// Everything is derived from whatever FBX files are present.
        /// </summary>
        public static void RebuildAll()
        {
            bool ok = false;

            try
            {
                ReimportCharacters();
                CharacterMaterials.SetupAll(force: true);
                RefreshRegistry();

                // The prefab is tracked and does not depend on the characters:
                // only (re)create it when it is missing.
                if (AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) == null)
                    BuildPrefab();
                ok = true;
            }
            catch (System.Exception ex)
            {
                Debug.LogException(ex);
            }

            if (Application.isBatchMode && IsCommandLineEntry(nameof(RebuildAll)))
                EditorApplication.Exit(ok ? 0 : 1);
        }

        private static bool IsCommandLineEntry(string method) =>
            System.Environment.GetCommandLineArgs().Any(a => a.EndsWith("CharacterPipeline." + method));

        private static IEnumerable<string> CharacterFbxPaths() =>
            AssetDatabase.FindAssets("t:Model", new[] { "Assets/SRACE/Characters" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(".fbx", System.StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, System.StringComparer.Ordinal);

        private static void ReimportCharacters()
        {
            foreach (var path in CharacterFbxPaths())
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }

        // ------------------------------------------------------------
        // Registry

        public static void RefreshRegistry()
        {
            var registry = AssetDatabase.LoadAssetAtPath<CharacterRegistry>(RegistryPath);

            if (registry == null)
            {
                registry = ScriptableObject.CreateInstance<CharacterRegistry>();
                Directory.CreateDirectory(Path.GetDirectoryName(RegistryPath));
                AssetDatabase.CreateAsset(registry, RegistryPath);
            }

            registry.setA.Clear();
            registry.setB.Clear();

            var strays = new List<string>();

            foreach (var path in CharacterFbxPaths())
            {
                var kind = CharacterImportPostprocessor.Classify(path);
                var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);

                switch (kind)
                {
                    case CharacterImportPostprocessor.Kind.SetA: registry.setA.Add(model); break;
                    case CharacterImportPostprocessor.Kind.SetB: registry.setB.Add(model); break;
                    case CharacterImportPostprocessor.Kind.Stray: strays.Add(path); break;
                }
            }

            BuildController(registry);

            EditorUtility.SetDirty(registry);
            AssetDatabase.SaveAssets();

            Debug.Log(
                $"[SRACE-v3] Character registry: set A {registry.setA.Count}, set B {registry.setB.Count}, " +
                $"clips {(registry.clipsComplete ? "complete" : "missing " + string.Join(", ", registry.missingClips))}" +
                (strays.Count > 0 ? $", {strays.Count} excluded: {string.Join("; ", strays)}" : "") + ".");
        }

        // ------------------------------------------------------------
        // Animator controller

        public static AnimationClip FindClip(string clipFile)
        {
            foreach (var path in CharacterFbxPaths())
            {
                if (CharacterImportPostprocessor.Classify(path) != CharacterImportPostprocessor.Kind.Animation)
                    continue;

                if (!string.Equals(Path.GetFileNameWithoutExtension(path), clipFile,
                        System.StringComparison.OrdinalIgnoreCase))
                    continue;

                return AssetDatabase.LoadAllAssetsAtPath(path)
                    .OfType<AnimationClip>()
                    .FirstOrDefault(c => !c.name.StartsWith("__preview__"));
            }

            return null;
        }

        private static void BuildController(CharacterRegistry registry)
        {
            if (AssetDatabase.LoadAssetAtPath<AnimatorController>(ControllerPath) != null)
                AssetDatabase.DeleteAsset(ControllerPath);

            var controller = AnimatorController.CreateAnimatorControllerAtPath(ControllerPath);
            controller.AddParameter("Sitting", AnimatorControllerParameterType.Bool);
            controller.AddParameter("Speed", AnimatorControllerParameterType.Float);

            var sm = controller.layers[0].stateMachine;
            var states = new Dictionary<string, AnimatorState>();

            registry.missingClips.Clear();

            for (int i = 0; i < States.Length; i++)
            {
                var (stateName, clipFile) = States[i];
                var state = sm.AddState(stateName, new Vector3(300f, 80f * i, 0f));
                var clip = FindClip(clipFile);

                if (clip == null)
                    registry.missingClips.Add(clipFile + ".fbx");

                state.motion = clip;
                states[stateName] = state;
            }

            var walk = states["Walk"];
            walk.speedParameterActive = true;
            walk.speedParameter = "Speed";
            sm.defaultState = walk;

            Transition(walk, states["StandToSit"], AnimatorConditionMode.If, false);
            Transition(states["StandToSit"], states["SittingIdle"], null, true);
            Transition(states["StandToSit"], states["SitToStand"], AnimatorConditionMode.IfNot, false);
            Transition(states["SittingIdle"], states["SitToStand"], AnimatorConditionMode.IfNot, false);
            Transition(states["SitToStand"], walk, null, true);

            registry.studentController = controller;
            registry.clipsComplete = registry.missingClips.Count == 0;

            EditorUtility.SetDirty(controller);
        }

        private static void Transition(AnimatorState from, AnimatorState to,
                                       AnimatorConditionMode? sitting, bool exitTime)
        {
            var t = from.AddTransition(to);
            t.hasExitTime = exitTime;
            t.exitTime = exitTime ? 0.95f : 0f;
            t.duration = exitTime ? 0.1f : 0.15f;

            if (sitting.HasValue)
                t.AddCondition(sitting.Value, 0f, "Sitting");
        }

        // ------------------------------------------------------------
        // StudentAgent prefab (placeholder figure)

        public static void BuildPrefab()
        {
            var root = new GameObject("StudentAgent");

            var nav = root.AddComponent<NavMeshAgent>();
            nav.agentTypeID = 0;
            nav.radius = 0.25f;
            nav.height = 1.7f;
            nav.speed = StudentAgent.WalkSpeed;
            nav.angularSpeed = 360f;
            nav.acceleration = 8f;
            nav.stoppingDistance = 0.02f;
            nav.autoBraking = true;
            nav.obstacleAvoidanceType = ObstacleAvoidanceType.MedQualityObstacleAvoidance;

            root.AddComponent<StudentAgent>();

            var placeholder = new GameObject("Placeholder").transform;
            placeholder.SetParent(root.transform, false);

            Part(placeholder, PrimitiveType.Capsule, "Body", new Vector3(0f, 0.7f, 0f), new Vector3(0.42f, 0.7f, 0.32f));
            Part(placeholder, PrimitiveType.Sphere, "Head", new Vector3(0f, 1.56f, 0f), new Vector3(0.24f, 0.26f, 0.24f));
            Part(placeholder, PrimitiveType.Cube, "Nose", new Vector3(0f, 1.56f, 0.12f), new Vector3(0.05f, 0.05f, 0.06f));

            Directory.CreateDirectory(Path.GetDirectoryName(PrefabPath));
            PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
            Object.DestroyImmediate(root);

            Debug.Log("[SRACE-v3] StudentAgent prefab saved to " + PrefabPath + ".");
        }

        private static void Part(Transform parent, PrimitiveType type, string name, Vector3 pos, Vector3 scale)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localScale = scale;
            Object.DestroyImmediate(go.GetComponent<Collider>());
        }
    }
}
