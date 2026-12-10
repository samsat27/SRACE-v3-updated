// CrowdWorldBuilder.cs: builds the hidden crowd world into room1.unity.
//
// Usage:
//   Menu  SRACE > Build Crowd World
//   Batch Unity.exe -batchmode -nographics -quit -projectPath <repo>
//           -executeMethod SRACE.EditorTools.CrowdWorldBuilder.BuildAll -logFile <log>
//
// Creates (idempotently) a static "CrowdWorld" root with furniture, door
// frames, a corridor, collider-only navigation geometry and a NavMeshSurface,
// bakes the NavMesh to an asset, and writes Assets/SRACE/Scenarios/seats.json.
// Geometry comes from Resources/classroom_real (room size only); zones, fans
// and lights are untouched.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.AI.Navigation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using SRACE.Core;
using SRACE.Crowd;
using SRACE.Environment;

namespace SRACE.EditorTools
{
    public static class CrowdWorldBuilder
    {
        public const string ScenePath = "Assets/room1.unity";
        public const string RootName = "CrowdWorld";
        public const string SeatsPath = "Assets/SRACE/Scenarios/seats.json";
        public const string NavMeshPath = "Assets/SRACE/Crowd/NavMesh/room1_navmesh.asset";
        public const string MaterialDir = "Assets/SRACE/Crowd/Materials";

        // Navigation agent (Humanoid, agent type 0).
        public const float AgentRadius = 0.25f;
        public const float AgentHeight = 1.7f;
        public const float AgentClimb = 0.2f;

        // Furniture (metres).
        public const float DeskWidth = 1.2f;
        public const float DeskDepth = 0.5f;
        public const float DeskHeight = 0.76f;
        public const float DeskInsetFromZoneEdge = 1.5f;   // desk centre from zone col edge
        public const float SeatHalfSpacing = 0.3f;          // chair x offset from desk centre
        public const float ChairBehindDesk = 0.45f;         // chair z = desk z + this
        public const float ApproachFromDeskCentre = 1.05f;  // aisle point beside the desk end
        public static readonly float[] ChairRowOffsets = { 1.05f, 2.0f }; // per zone row

        public const float SeatedYaw = 180f; // students face the front (-z)

        [MenuItem("SRACE/Build Crowd World")]
        public static void BuildFromMenu()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            Build();
        }

        /// <summary>Batch entry point. Exits the Editor with 0 on success.</summary>
        public static void BuildAll()
        {
            bool ok = false;

            try
            {
                ok = Build();
            }
            catch (System.Exception ex)
            {
                Debug.LogException(ex);
            }

            if (Application.isBatchMode)
                EditorApplication.Exit(ok ? 0 : 1);
        }

        public static bool Build()
        {
            var cfg = LoadConfig();

            if (cfg == null)
                return false;

            ConfigureAgentSettings();

            var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

            var old = GameObject.Find(RootName);
            if (old != null)
                Object.DestroyImmediate(old);

            var mats = LoadMaterials();
            var root = new GameObject(RootName);

            var seatMap = BuildFurniture(root.transform, cfg, mats);
            BuildCorridorAndDoors(root.transform, cfg, mats);
            BuildNavGeometry(root.transform, cfg);
            BuildPoints(root.transform, cfg);

            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                GameObjectUtility.SetStaticEditorFlags(t.gameObject,
                    StaticEditorFlags.BatchingStatic | StaticEditorFlags.OccluderStatic |
                    StaticEditorFlags.OccludeeStatic | StaticEditorFlags.ContributeGI |
                    StaticEditorFlags.ReflectionProbeStatic);

            var surface = BakeNavMesh(root);

            WriteSeats(seatMap);

            SetupSimulation(root);

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();

            Debug.Log(
                $"[SRACE-v3] Crowd world built: {seatMap.seats.Count} seats, " +
                $"NavMesh {(surface.navMeshData != null ? "baked" : "MISSING")} " +
                $"(agent r {AgentRadius} h {AgentHeight}).");

            return surface.navMeshData != null;
        }

        // ------------------------------------------------------------
        // Config and settings

        private static RoomConfig LoadConfig()
        {
            var asset = Resources.Load<TextAsset>("classroom_real");

            if (asset == null)
            {
                Debug.LogError("[SRACE-v3] Resources/classroom_real not found.");
                return null;
            }

            var cfg = RoomConfigLoader.LoadFromTextAsset(asset);
            var errors = TwinSelfCheck.CheckConfig(cfg);

            if (errors.Count > 0)
            {
                foreach (var e in errors)
                    Debug.LogError("[SRACE-v3] Config: " + e);
                return null;
            }

            return cfg;
        }

        /// <summary>Humanoid agent type: slimmer than the default so it fits between desks.</summary>
        private static void ConfigureAgentSettings()
        {
            var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/NavMeshAreas.asset");

            if (assets == null || assets.Length == 0)
            {
                Debug.LogWarning("[SRACE-v3] NavMeshAreas.asset not found; using default agent.");
                return;
            }

            var so = new SerializedObject(assets[0]);
            var settings = so.FindProperty("m_Settings");

            for (int i = 0; i < settings.arraySize; i++)
            {
                var s = settings.GetArrayElementAtIndex(i);

                if (s.FindPropertyRelative("agentTypeID").intValue != 0)
                    continue;

                s.FindPropertyRelative("agentRadius").floatValue = AgentRadius;
                s.FindPropertyRelative("agentHeight").floatValue = AgentHeight;
                s.FindPropertyRelative("agentClimb").floatValue = AgentClimb;
                s.FindPropertyRelative("minRegionArea").floatValue = 0.5f;
            }

            so.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.SaveAssets();
        }

        // ------------------------------------------------------------
        // Layout (single source for chairs and seats.json)

        public static List<Seat> ComputeSeats(RoomConfig cfg)
        {
            var seats = new List<Seat>();
            float zoneW = cfg.width / cfg.nZoneCols;
            float zoneH = cfg.depth / cfg.nZoneRows;

            for (int r = 0; r < cfg.nZoneRows; r++)
            {
                for (int k = 0; k < ChairRowOffsets.Length; k++)
                {
                    float chairZ = r * zoneH + ChairRowOffsets[k];
                    int deskRow = r * ChairRowOffsets.Length + k;

                    for (int c = 0; c < cfg.nZoneCols; c++)
                    {
                        float[] deskXs =
                        {
                            c * zoneW + DeskInsetFromZoneEdge,
                            (c + 1) * zoneW - DeskInsetFromZoneEdge
                        };

                        foreach (float deskX in deskXs)
                        {
                            for (int side = -1; side <= 1; side += 2)
                            {
                                int zoneIndex = r * cfg.nZoneCols + c;

                                seats.Add(new Seat
                                {
                                    zone_index = zoneIndex,
                                    zone = ZoneLayout.ZoneOrder[zoneIndex],
                                    desk_row = deskRow,
                                    x = deskX + side * SeatHalfSpacing,
                                    z = chairZ,
                                    facing_deg = SeatedYaw,
                                    approach_x = deskX + side * ApproachFromDeskCentre,
                                    approach_z = chairZ
                                });
                            }
                        }
                    }
                }
            }

            seats.Sort((a, b) => a.desk_row != b.desk_row
                ? a.desk_row.CompareTo(b.desk_row)
                : a.x.CompareTo(b.x));

            for (int i = 0; i < seats.Count; i++)
                seats[i].id = "S" + (i + 1).ToString("00");

            return seats;
        }

        // ------------------------------------------------------------
        // Furniture

        private struct Mats
        {
            public Material desk, chair, board, corridor, frame, wall;
        }

        private static Mats LoadMaterials()
        {
            Directory.CreateDirectory(MaterialDir);

            return new Mats
            {
                desk = GetMaterial("Desk", new Color(0.55f, 0.40f, 0.26f)),
                chair = GetMaterial("Chair", new Color(0.20f, 0.32f, 0.55f)),
                board = GetMaterial("Whiteboard", new Color(0.97f, 0.97f, 0.97f)),
                corridor = GetMaterial("Corridor", new Color(0.62f, 0.62f, 0.60f)),
                frame = GetMaterial("DoorFrame", new Color(0.30f, 0.22f, 0.16f)),
                wall = GetMaterial("CorridorWall", new Color(0.80f, 0.79f, 0.76f))
            };
        }

        private static Material GetMaterial(string name, Color color)
        {
            string path = MaterialDir + "/" + name + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);

            if (mat == null)
            {
                mat = new Material(Shader.Find("Standard"));
                AssetDatabase.CreateAsset(mat, path);
            }

            mat.color = color;
            mat.SetFloat("_Glossiness", 0.2f);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static SeatMap BuildFurniture(Transform root, RoomConfig cfg, Mats mats)
        {
            var furniture = new GameObject("Furniture").transform;
            furniture.SetParent(root, false);

            var seats = ComputeSeats(cfg);
            var desks = new HashSet<(float, float)>();

            foreach (var s in seats)
            {
                float deskX = s.x - Mathf.Sign(s.approach_x - s.x) * SeatHalfSpacing;
                float deskZ = s.z - ChairBehindDesk;

                if (desks.Add((Mathf.Round(deskX * 100f), Mathf.Round(deskZ * 100f))))
                    BuildDesk(furniture, $"Desk_R{s.desk_row}_X{deskX:F1}", deskX, deskZ, mats.desk);

                BuildChair(furniture, s, mats.chair);
            }

            // Whiteboard on the front wall (z = 0), visual only.
            Box(root, "Whiteboard", new Vector3(cfg.width / 2f, 1.5f, 0.02f),
                new Vector3(3.0f, 1.2f, 0.03f), mats.board, false);

            return new SeatMap
            {
                room = "classroom_real",
                width = cfg.width,
                depth = cfg.depth,
                desk_rows = cfg.nZoneRows * ChairRowOffsets.Length,
                seats = seats
            };
        }

        private static void BuildDesk(Transform parent, string name, float x, float z, Material mat)
        {
            var desk = new GameObject(name);
            desk.transform.SetParent(parent, false);
            desk.transform.localPosition = new Vector3(x, 0f, z);

            // One collider for the whole volume: a NavMesh obstacle.
            var col = desk.AddComponent<BoxCollider>();
            col.center = new Vector3(0f, DeskHeight / 2f, 0f);
            col.size = new Vector3(DeskWidth, DeskHeight, DeskDepth);

            var mod = desk.AddComponent<NavMeshModifier>();
            mod.overrideArea = true;
            mod.area = 1; // Not Walkable

            var t = desk.transform;
            Box(t, "Top", new Vector3(0f, DeskHeight - 0.02f, 0f),
                new Vector3(DeskWidth, 0.04f, DeskDepth), mat, false);
            Box(t, "LegL", new Vector3(-DeskWidth / 2f + 0.03f, (DeskHeight - 0.04f) / 2f, 0f),
                new Vector3(0.04f, DeskHeight - 0.04f, DeskDepth - 0.04f), mat, false);
            Box(t, "LegR", new Vector3(DeskWidth / 2f - 0.03f, (DeskHeight - 0.04f) / 2f, 0f),
                new Vector3(0.04f, DeskHeight - 0.04f, DeskDepth - 0.04f), mat, false);
            Box(t, "Modesty", new Vector3(0f, 0.45f, -DeskDepth / 2f + 0.03f),
                new Vector3(DeskWidth - 0.08f, 0.5f, 0.02f), mat, false);
        }

        /// <summary>Chair has no collider: it is not a NavMesh obstacle, so agents can reach the seat.</summary>
        private static void BuildChair(Transform parent, Seat s, Material mat)
        {
            var chair = new GameObject("Chair_" + s.id);
            chair.transform.SetParent(parent, false);
            chair.transform.localPosition = s.Position;
            chair.transform.localRotation = Quaternion.Euler(0f, s.facing_deg, 0f);

            // Local +z = the direction the seated student faces; backrest at local -z.
            var t = chair.transform;
            Box(t, "Seat", new Vector3(0f, 0.45f, 0f), new Vector3(0.42f, 0.04f, 0.42f), mat, false);
            Box(t, "Back", new Vector3(0f, 0.68f, -0.2f), new Vector3(0.42f, 0.42f, 0.03f), mat, false);

            for (int i = 0; i < 4; i++)
            {
                float lx = (i % 2 == 0 ? -1 : 1) * 0.18f;
                float lz = (i < 2 ? -1 : 1) * 0.18f;
                Box(t, "Leg" + i, new Vector3(lx, 0.215f, lz), new Vector3(0.03f, 0.43f, 0.03f), mat, false);
            }
        }

        // ------------------------------------------------------------
        // Corridor, door frames

        private static void BuildCorridorAndDoors(Transform root, RoomConfig cfg, Mats mats)
        {
            var corridor = new GameObject("Corridor").transform;
            corridor.SetParent(root, false);

            float cw = ClassroomFixtures.CorridorWidth;
            float t = ClassroomFixtures.WallThickness;
            float d = cfg.depth;
            float h = cfg.ceilingHeight;

            // Visible corridor floor (also walkable: has a collider). It runs
            // under the left wall up to x = 0 so the doorways have a floor.
            Box(corridor, "CorridorFloor", new Vector3(-(t + cw) / 2f, -0.025f, d / 2f),
                new Vector3(t + cw, 0.05f, d + 2f * t), mats.corridor, true);

            // Outer corridor wall, kept low so the room stays visible from outside.
            Box(corridor, "CorridorWall", new Vector3(-t - cw - t / 2f, 0.6f, d / 2f),
                new Vector3(t, 1.2f, d + 2f * t), mats.wall, true);

            foreach (var (label, zMin, zMax) in new[]
            {
                ("Entrance", ClassroomFixtures.EntranceZMin(d), ClassroomFixtures.EntranceZMax(d)),
                ("Exit", ClassroomFixtures.ExitZMin(d), ClassroomFixtures.ExitZMax(d))
            })
            {
                var frame = new GameObject("DoorFrame_" + label).transform;
                frame.SetParent(root, false);

                float doorH = Mathf.Min(ClassroomFixtures.DoorHeight, h);

                Box(frame, "PostA", new Vector3(-t / 2f, doorH / 2f, zMin + 0.03f),
                    new Vector3(t + 0.04f, doorH, 0.06f), mats.frame, false);
                Box(frame, "PostB", new Vector3(-t / 2f, doorH / 2f, zMax - 0.03f),
                    new Vector3(t + 0.04f, doorH, 0.06f), mats.frame, false);
                Box(frame, "Head", new Vector3(-t / 2f, doorH - 0.03f, (zMin + zMax) / 2f),
                    new Vector3(t + 0.04f, 0.06f, zMax - zMin), mats.frame, false);
            }
        }

        // ------------------------------------------------------------
        // Collider-only navigation geometry (the runtime room is built at
        // Play time, so the bake needs its own copy of floor and walls).

        private static void BuildNavGeometry(Transform root, RoomConfig cfg)
        {
            var nav = new GameObject("NavGeometry").transform;
            nav.SetParent(root, false);

            float w = cfg.width, d = cfg.depth, h = cfg.ceilingHeight;
            float t = ClassroomFixtures.WallThickness;
            float cw = ClassroomFixtures.CorridorWidth;

            NavBox(nav, "Nav_Floor", new Vector3(w / 2f, -0.025f, d / 2f), new Vector3(w, 0.05f, d));

            // Front (z = 0) and back (z = depth) walls, extended over the corridor ends.
            float xMin = -t - cw - t;
            float xMax = w + t;
            NavBox(nav, "Nav_Wall_Front", new Vector3((xMin + xMax) / 2f, h / 2f, -t / 2f),
                new Vector3(xMax - xMin, h, t));
            NavBox(nav, "Nav_Wall_Back", new Vector3((xMin + xMax) / 2f, h / 2f, d + t / 2f),
                new Vector3(xMax - xMin, h, t));
            NavBox(nav, "Nav_Wall_Right", new Vector3(w + t / 2f, h / 2f, d / 2f),
                new Vector3(t, h, d));

            // Left wall with the two door gaps (same split as RoomBuilder).
            float e0 = ClassroomFixtures.EntranceZMin(d), e1 = ClassroomFixtures.EntranceZMax(d);
            float x0 = ClassroomFixtures.ExitZMin(d), x1 = ClassroomFixtures.ExitZMax(d);

            NavWallZ(nav, "Nav_Wall_Left_Front", -t / 2f, t, h, 0f, e0);
            NavWallZ(nav, "Nav_Wall_Left_Middle", -t / 2f, t, h, e1, x0);
            NavWallZ(nav, "Nav_Wall_Left_Back", -t / 2f, t, h, x1, d);
        }

        private static void NavWallZ(Transform parent, string name, float x, float t, float h,
                                     float zMin, float zMax)
        {
            if (zMax - zMin < 0.01f)
                return;

            NavBox(parent, name, new Vector3(x, h / 2f, (zMin + zMax) / 2f),
                new Vector3(t, h, zMax - zMin));
        }

        // ------------------------------------------------------------
        // Spawn / door points

        public const string EntranceOutside = "Entrance_Outside";
        public const string EntranceInside = "Entrance_Inside";
        public const string ExitOutside = "Exit_Outside";
        public const string ExitInside = "Exit_Inside";

        private static void BuildPoints(Transform root, RoomConfig cfg)
        {
            var pts = new GameObject("Points").transform;
            pts.SetParent(root, false);

            float d = cfg.depth;
            float outsideX = -ClassroomFixtures.WallThickness - ClassroomFixtures.CorridorWidth / 2f;

            Point(pts, EntranceOutside, new Vector3(outsideX, 0f, ClassroomFixtures.EntranceCentreZ(d)));
            Point(pts, EntranceInside, new Vector3(0.45f, 0f, ClassroomFixtures.EntranceCentreZ(d)));
            Point(pts, ExitOutside, new Vector3(outsideX, 0f, ClassroomFixtures.ExitCentreZ(d)));
            Point(pts, ExitInside, new Vector3(0.45f, 0f, ClassroomFixtures.ExitCentreZ(d)));
        }

        private static void Point(Transform parent, string name, Vector3 pos)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
        }

        // ------------------------------------------------------------
        // NavMesh bake

        private static NavMeshSurface BakeNavMesh(GameObject root)
        {
            var surface = root.AddComponent<NavMeshSurface>();
            surface.agentTypeID = 0;
            surface.collectObjects = CollectObjects.Children;
            surface.useGeometry = NavMeshCollectGeometry.PhysicsColliders;
            surface.overrideVoxelSize = true;
            surface.voxelSize = 0.05f;

            var settings = NavMesh.GetSettingsByID(0);
            Debug.Log($"[SRACE-v3] Baking NavMesh with agent radius {settings.agentRadius}, " +
                      $"height {settings.agentHeight}, climb {settings.agentClimb}.");

            surface.BuildNavMesh();

            if (surface.navMeshData == null)
            {
                Debug.LogError("[SRACE-v3] NavMesh bake produced no data.");
                return surface;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(NavMeshPath));

            if (AssetDatabase.LoadAssetAtPath<NavMeshData>(NavMeshPath) != null)
                AssetDatabase.DeleteAsset(NavMeshPath);

            var data = surface.navMeshData;
            data.name = "room1_navmesh";
            AssetDatabase.CreateAsset(data, NavMeshPath);

            surface.navMeshData = AssetDatabase.LoadAssetAtPath<NavMeshData>(NavMeshPath);
            EditorUtility.SetDirty(surface);

            return surface;
        }

        // ------------------------------------------------------------
        // CrowdSimulation object (scheduler), kept separate from the static world

        public const string SimulationName = "CrowdSimulation";
        public const string ScenarioDir = "Assets/SRACE/Scenarios";

        /// <summary>Scenario JSON files in the Scenarios folder (seats.json excluded), sorted by name.</summary>
        public static TextAsset[] FindScenarioAssets() =>
            AssetDatabase.FindAssets("t:TextAsset", new[] { ScenarioDir })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(".json") && Path.GetFileName(p) != "seats.json")
                .OrderBy(p => p, System.StringComparer.Ordinal)
                .Select(AssetDatabase.LoadAssetAtPath<TextAsset>)
                .ToArray();

        private static void SetupSimulation(GameObject world)
        {
            if (AssetDatabase.LoadAssetAtPath<GameObject>(CharacterPipeline.PrefabPath) == null)
                CharacterPipeline.BuildPrefab();

            if (AssetDatabase.LoadAssetAtPath<CharacterRegistry>(CharacterPipeline.RegistryPath) == null)
                CharacterPipeline.RefreshRegistry();

            AssetDatabase.ImportAsset(ScenarioDir, ImportAssetOptions.ImportRecursive);

            var go = GameObject.Find(SimulationName);
            if (go == null)
                go = new GameObject(SimulationName);

            var scheduler = go.GetComponent<CrowdScheduler>();
            if (scheduler == null)
                scheduler = go.AddComponent<CrowdScheduler>();

            if (go.GetComponent<GroundTruthLogger>() == null)
                go.AddComponent<GroundTruthLogger>();

            // Keep the user's scenario choice and seed; refresh everything else.
            scheduler.scenarios = FindScenarioAssets();
            scheduler.scenarioIndex = Mathf.Clamp(scheduler.scenarioIndex, 0, Mathf.Max(0, scheduler.scenarios.Length - 1));
            scheduler.seatsAsset = AssetDatabase.LoadAssetAtPath<TextAsset>(SeatsPath);
            scheduler.studentPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(CharacterPipeline.PrefabPath);
            scheduler.registry = AssetDatabase.LoadAssetAtPath<CharacterRegistry>(CharacterPipeline.RegistryPath);
            scheduler.entranceOutside = world.transform.Find("Points/" + EntranceOutside);
            scheduler.exitOutside = world.transform.Find("Points/" + ExitOutside);

            EditorUtility.SetDirty(scheduler);

            Debug.Log($"[SRACE-v3] CrowdSimulation: {scheduler.scenarios.Length} scenarios " +
                      $"({string.Join(", ", scheduler.scenarios.Select(s => s.name))}).");
        }

        // ------------------------------------------------------------
        // seats.json

        private static void WriteSeats(SeatMap map)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SeatsPath));
            File.WriteAllText(SeatsPath, map.ToJson() + "\n");
            AssetDatabase.ImportAsset(SeatsPath, ImportAssetOptions.ForceUpdate);
        }

        // ------------------------------------------------------------
        // Primitive helpers

        private static GameObject Box(Transform parent, string name, Vector3 localPos,
                                      Vector3 size, Material mat, bool keepCollider)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = size;
            go.GetComponent<Renderer>().sharedMaterial = mat;

            if (!keepCollider)
                Object.DestroyImmediate(go.GetComponent<Collider>());

            return go;
        }

        private static void NavBox(Transform parent, string name, Vector3 centre, Vector3 size)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = centre;
            go.AddComponent<BoxCollider>().size = size;
        }
    }
}
