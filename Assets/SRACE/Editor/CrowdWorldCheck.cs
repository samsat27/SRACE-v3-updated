// CrowdWorldCheck.cs: batch checks for the hidden crowd world.
//
// Run from SelfCheckBatch after room1 is opened. Verifies seats, chairs,
// the NavMesh and that the runtime assembly cannot see the crowd assembly.

using System.Collections.Generic;
using System.Linq;
using Unity.AI.Navigation;
using UnityEditor;
using UnityEngine;
using UnityEngine.AI;
using SRACE.Core;
using SRACE.Crowd;

namespace SRACE.EditorTools
{
    public static class CrowdWorldCheck
    {
        public const int ExpectedSeats = 48;
        public const int ExpectedSeatsPerZone = 8;
        public const float MinBoundaryDistance = 0.5f;

        public static List<string> Run(RoomConfig cfg)
        {
            var errors = new List<string>();

            CheckAssemblyIsolation(errors);

            if (cfg == null)
            {
                errors.Add("Crowd world: no config.");
                return errors;
            }

            var root = GameObject.Find(CrowdWorldBuilder.RootName);

            if (root == null)
            {
                errors.Add("Crowd world: no CrowdWorld root in room1 (run SRACE > Build Crowd World).");
                return errors;
            }

            var map = CheckSeats(errors, cfg, root);
            CheckNavMesh(errors, root, map);
            CheckCharacters(errors);
            CheckSimulation(errors);

            return errors;
        }

        public static readonly string[] DemoScenarios = { "break_and_return", "regular_lecture", "sparse_lab" };

        /// <summary>CrowdSimulation wiring and the three demo scenarios.</summary>
        public static void CheckSimulation(List<string> errors)
        {
            var schedulers = Object.FindObjectsByType<CrowdScheduler>(FindObjectsSortMode.None);

            if (schedulers.Length != 1)
            {
                errors.Add($"Crowd: {schedulers.Length} CrowdScheduler(s) in room1, expected 1.");
                return;
            }

            var s = schedulers[0];

            if (s.seatsAsset == null || s.studentPrefab == null ||
                s.entranceOutside == null || s.exitOutside == null)
                errors.Add("Crowd: CrowdScheduler references are not all set.");

            // The registry is generated and git-ignored: the scene must not pin it.
            if (s.registry != null)
                errors.Add("Crowd: CrowdScheduler.registry is set in the scene; leave it empty (loaded by path).");

            if (s.GetComponent<SRACEApiClient>() != null || s.GetComponent<SRACEManager>() != null)
                errors.Add("Crowd: CrowdScheduler shares a GameObject with the API client/manager.");

            if (s.GetComponent<GroundTruthLogger>() == null)
                errors.Add("Crowd: CrowdSimulation has no GroundTruthLogger.");

            if (Object.FindObjectsByType<GroundTruthLogger>(FindObjectsSortMode.None).Length != 1)
                errors.Add("Crowd: expected exactly one GroundTruthLogger in room1.");

            var names = (s.scenarios ?? new TextAsset[0]).Where(t => t != null).Select(t => t.name).ToArray();

            foreach (var demo in DemoScenarios)
                if (!names.Contains(demo))
                    errors.Add("Crowd: scenario " + demo + " is not in the scheduler's list.");

            foreach (var asset in s.scenarios.Where(t => t != null))
            {
                var sc = Scenario.FromJson(asset.text);

                if (sc == null || sc.events == null || sc.events.Count == 0)
                {
                    errors.Add("Crowd: scenario " + asset.name + " has no events.");
                    continue;
                }

                if (sc.name != asset.name)
                    errors.Add($"Crowd: scenario file {asset.name} declares name '{sc.name}'.");

                if (DemoScenarios.Contains(sc.name) && sc.Characters != CharacterSet.B)
                    errors.Add($"Crowd: demo scenario {sc.name} must use held-out character set B.");

                foreach (var ev in sc.events)
                {
                    string type = (ev.type ?? "").ToLowerInvariant();

                    if (type != "arrive" && type != "leave" && type != "break" && type != "leave_all")
                        errors.Add($"Crowd: scenario {sc.name} has unknown event type '{ev.type}'.");

                    if (ev.t < 0f || ev.t > sc.duration_s)
                        errors.Add($"Crowd: scenario {sc.name} event at t {ev.t} outside 0..{sc.duration_s}.");
                }
            }

            var paths = AssetDatabase.FindAssets("t:TextAsset")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.Contains("/Resources/"))
                .ToList();

            foreach (var demo in DemoScenarios.Append("seats"))
                if (paths.Any(p => System.IO.Path.GetFileNameWithoutExtension(p) == demo))
                    errors.Add("Crowd: " + demo + " exists under a Resources folder.");
        }

        /// <summary>Registry split and StudentAgent prefab. Missing clips/models are warnings only.</summary>
        public static void CheckCharacters(List<string> errors)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(CharacterPipeline.PrefabPath);

            if (prefab == null)
                errors.Add("Characters: StudentAgent prefab missing (run SRACE > Rebuild Characters).");
            else if (prefab.GetComponent<StudentAgent>() == null ||
                     prefab.GetComponent<NavMeshAgent>() == null ||
                     prefab.transform.Find("Placeholder") == null)
                errors.Add("Characters: StudentAgent prefab lacks StudentAgent, NavMeshAgent or Placeholder.");

            var registry = AssetDatabase.LoadAssetAtPath<CharacterRegistry>(CharacterPipeline.RegistryPath);

            bool fbxPresent = AssetDatabase.FindAssets("t:Model", new[] { "Assets/SRACE/Characters" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Any(p => CharacterImportPostprocessor.Classify(p) != CharacterImportPostprocessor.Kind.None);

            if (registry == null)
            {
                // A fresh clone without the (non-redistributable) Mixamo files is valid.
                if (fbxPresent)
                    errors.Add("Characters: FBX files present but no registry (run SRACE > Rebuild Characters).");
                else
                    Debug.LogWarning("[SRACE-v3] Characters: none downloaded (docs/CHARACTERS.md); " +
                                     "students will use the placeholder figure.");
                return;
            }

            var a = registry.setA.Where(m => m != null).Select(AssetDatabase.GetAssetPath).ToList();
            var b = registry.setB.Where(m => m != null).Select(AssetDatabase.GetAssetPath).ToList();

            if (a.Intersect(b).Any())
                errors.Add("Characters: a model is in both set A and set B.");

            foreach (var p in a)
                if (CharacterImportPostprocessor.Classify(p) != CharacterImportPostprocessor.Kind.SetA)
                    errors.Add("Characters: set A contains " + p);

            foreach (var p in b)
                if (CharacterImportPostprocessor.Classify(p) != CharacterImportPostprocessor.Kind.SetB)
                    errors.Add("Characters: set B contains " + p);

            if (registry.setA.Count != a.Count || registry.setB.Count != b.Count)
                errors.Add("Characters: registry has missing (null) model entries.");

            foreach (var p in a.Concat(b))
            {
                var importer = AssetImporter.GetAtPath(p) as ModelImporter;
                if (importer == null || importer.animationType != ModelImporterAnimationType.Human)
                    errors.Add("Characters: " + p + " is not rigged as Humanoid.");

                // Textured, opaque/cutout Standard materials (not the untextured import).
                var mats = CharacterMaterials.Materials(p);

                if (mats.Count == 0)
                    errors.Add("Characters: " + p + " has no materials.");

                foreach (var m in mats)
                {
                    if (m.shader == null || m.shader.name != "Standard")
                        errors.Add($"Characters: {p} material {m.name} is not Standard.");
                    else if (m.mainTexture == null)
                        errors.Add($"Characters: {p} material {m.name} has no albedo texture.");
                    else if (m.GetFloat("_Mode") > 1.5f)
                        errors.Add($"Characters: {p} material {m.name} is transparent.");
                }
            }

            Debug.Log($"[SRACE-v3] Characters: set A {a.Count}, set B {b.Count}, " +
                      $"clips {(registry.clipsComplete ? "complete" : "MISSING " + string.Join(", ", registry.missingClips))}.");

            if (!registry.clipsComplete)
                Debug.LogWarning("[SRACE-v3] Characters: clips missing, students will use the placeholder figure.");
        }

        /// <summary>SRACE.Runtime (API client, manager) must not reference SRACE.Crowd.</summary>
        public static void CheckAssemblyIsolation(List<string> errors)
        {
            var runtime = typeof(SRACEApiClient).Assembly;
            var crowd = typeof(SeatMap).Assembly;

            if (runtime == crowd)
            {
                errors.Add("Isolation: API client and crowd code are in the same assembly.");
                return;
            }

            if (runtime.GetName().Name != "SRACE.Runtime")
                errors.Add($"Isolation: API client is in '{runtime.GetName().Name}', expected SRACE.Runtime.");

            if (runtime.GetReferencedAssemblies().Any(a => a.Name == crowd.GetName().Name))
                errors.Add("Isolation: SRACE.Runtime references " + crowd.GetName().Name + ".");
        }

        private static SeatMap CheckSeats(List<string> errors, RoomConfig cfg, GameObject root)
        {
            var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(CrowdWorldBuilder.SeatsPath);

            if (asset == null)
            {
                errors.Add("Seats: " + CrowdWorldBuilder.SeatsPath + " missing.");
                return null;
            }

            if (AssetDatabase.FindAssets("seats t:TextAsset")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Any(p => p.Contains("/Resources/")))
                errors.Add("Seats: a seats file exists under a Resources folder.");

            var map = SeatMap.FromJson(asset.text);

            if (map == null || map.seats == null)
            {
                errors.Add("Seats: seats.json could not be parsed.");
                return null;
            }

            if (map.seats.Count != ExpectedSeats)
                errors.Add($"Seats: {map.seats.Count}, expected {ExpectedSeats}.");

            float zoneW = cfg.width / cfg.nZoneCols;
            float zoneH = cfg.depth / cfg.nZoneRows;
            var perZone = new int[6];
            var ids = new HashSet<string>();
            var furniture = root.transform.Find("Furniture");

            foreach (var s in map.seats)
            {
                if (!ids.Add(s.id))
                    errors.Add("Seats: duplicate id " + s.id);

                int col = Mathf.FloorToInt(s.x / zoneW);
                int row = Mathf.FloorToInt(s.z / zoneH);

                if (col < 0 || col >= cfg.nZoneCols || row < 0 || row >= cfg.nZoneRows)
                {
                    errors.Add($"Seats: {s.id} at ({s.x:F2}, {s.z:F2}) is outside the room.");
                    continue;
                }

                int index = row * cfg.nZoneCols + col;
                string label = ZoneLayout.ZoneOrder[index];

                if (s.zone != label || s.zone_index != index)
                    errors.Add($"Seats: {s.id} tagged {s.zone}/{s.zone_index}, geometry says {label}/{index}.");

                perZone[index]++;

                float dx = Mathf.Min(s.x - col * zoneW, (col + 1) * zoneW - s.x);
                float dz = Mathf.Min(s.z - row * zoneH, (row + 1) * zoneH - s.z);

                if (Mathf.Min(dx, dz) < MinBoundaryDistance)
                    errors.Add($"Seats: {s.id} is {Mathf.Min(dx, dz):F2} m from a zone edge (< {MinBoundaryDistance}).");

                var chair = furniture != null ? furniture.Find("Chair_" + s.id) : null;

                if (chair == null)
                    errors.Add("Seats: no chair for " + s.id);
                else if (Vector3.Distance(chair.position, s.Position) > 0.01f)
                    errors.Add($"Seats: Chair_{s.id} at {chair.position}, seat at {s.Position}.");
            }

            for (int i = 0; i < 6; i++)
                if (perZone[i] != ExpectedSeatsPerZone)
                    errors.Add($"Seats: zone {ZoneLayout.ZoneOrder[i]} has {perZone[i]}, expected {ExpectedSeatsPerZone}.");

            return map;
        }

        private static void CheckNavMesh(List<string> errors, GameObject root, SeatMap map)
        {
            var surface = root.GetComponent<NavMeshSurface>();

            if (surface == null || surface.navMeshData == null)
            {
                errors.Add("NavMesh: CrowdWorld has no baked NavMeshSurface data.");
                return;
            }

            // Make sure the data is live in this (batch) Editor session.
            if (NavMesh.CalculateTriangulation().vertices.Length == 0)
            {
                surface.RemoveData();
                surface.AddData();
            }

            if (NavMesh.CalculateTriangulation().vertices.Length == 0)
            {
                errors.Add("NavMesh: no triangles loaded.");
                return;
            }

            Vector3 entrance = PointPos(errors, root, CrowdWorldBuilder.EntranceOutside);
            Vector3 exit = PointPos(errors, root, CrowdWorldBuilder.ExitOutside);

            if (errors.Count > 0)
                return;

            CheckPath(errors, "Entrance -> Exit", entrance, exit);

            // Desks must be holes in the NavMesh, so students path around them.
            int desks = 0;
            foreach (Transform child in root.transform.Find("Furniture"))
            {
                if (!child.name.StartsWith("Desk_"))
                    continue;

                desks++;

                if (NavMesh.SamplePosition(child.position, out _, 0.2f, NavMesh.AllAreas))
                    errors.Add($"NavMesh: walkable surface under {child.name}.");
            }

            if (desks != ExpectedSeats / 2)
                errors.Add($"Furniture: {desks} desks, expected {ExpectedSeats / 2}.");

            if (map == null)
                return;

            int unreachable = 0;

            foreach (var s in map.seats)
                if (!CheckPath(errors, "Entrance -> " + s.id, entrance, s.Approach))
                    unreachable++;

            if (unreachable == 0)
                Debug.Log($"[SRACE-v3] NavMesh: entrance reaches all {map.seats.Count} seat approach points and the exit.");
        }

        private static Vector3 PointPos(List<string> errors, GameObject root, string name)
        {
            var t = root.transform.Find("Points/" + name);

            if (t == null)
            {
                errors.Add("NavMesh: point " + name + " missing.");
                return Vector3.zero;
            }

            return t.position;
        }

        private static bool CheckPath(List<string> errors, string label, Vector3 from, Vector3 to)
        {
            if (!NavMesh.SamplePosition(from, out var a, 0.3f, NavMesh.AllAreas) ||
                !NavMesh.SamplePosition(to, out var b, 0.3f, NavMesh.AllAreas))
            {
                errors.Add($"NavMesh: {label}: endpoint not on the NavMesh.");
                return false;
            }

            var path = new NavMeshPath();

            if (!NavMesh.CalculatePath(a.position, b.position, NavMesh.AllAreas, path) ||
                path.status != NavMeshPathStatus.PathComplete)
            {
                errors.Add($"NavMesh: {label}: no complete path ({path.status}).");
                return false;
            }

            return true;
        }
    }
}
