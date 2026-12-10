// TwinSelfCheck.cs: verifies the digital twin has exactly 6 zones,
// 6 fans and 6 lights laid out as the backend expects.
//
// CheckConfig works on the loaded config only (usable from batchmode).
// CheckScene also verifies the objects SRACEManager instantiated.
// Both only read geometry; neither touches occupancy.

using System.Collections.Generic;
using UnityEngine;
using SRACE.Environment;

namespace SRACE.Core
{
    public static class TwinSelfCheck
    {
        private const float Tolerance = 0.001f;

        /// <summary>Config-level checks. Returns the list of failures (empty = pass).</summary>
        public static List<string> CheckConfig(RoomConfig cfg)
        {
            var errors = new List<string>();

            if (cfg == null)
            {
                errors.Add("Config is null.");
                return errors;
            }

            Expect(errors, cfg.nZoneRows == 3, $"Zone rows = {cfg.nZoneRows}, expected 3.");
            Expect(errors, cfg.nZoneCols == 2, $"Zone cols = {cfg.nZoneCols}, expected 2.");
            Expect(errors, cfg.NZones == 6, $"Zones = {cfg.NZones}, expected 6.");
            Expect(errors, cfg.zones.Count == 6, $"Zone list length = {cfg.zones.Count}, expected 6.");
            Expect(errors, cfg.NFans == 6, $"Fans = {cfg.NFans}, expected 6.");
            Expect(errors, cfg.NLights == 6, $"Lights = {cfg.NLights}, expected 6.");
            Expect(errors, cfg.NProjectors == 0, $"Projectors = {cfg.NProjectors}, expected 0.");
            Expect(errors, Mathf.Abs(cfg.MaxPowerWatts - 690f) < 0.01f,
                $"Max power = {cfg.MaxPowerWatts} W, expected 690 W.");

            if (errors.Count > 0)
                return errors; // geometry checks below assume 6/6/6

            // Zones: row-major, tiling the room exactly.
            float zoneW = cfg.width / cfg.nZoneCols;
            float zoneH = cfg.depth / cfg.nZoneRows;
            float totalArea = 0f;

            for (int i = 0; i < 6; i++)
            {
                var z = cfg.zones[i];
                int row = i / 2, col = i % 2;

                Expect(errors, z.row == row && z.col == col,
                    $"Zone {i} is (row {z.row}, col {z.col}), expected (row {row}, col {col}).");
                Expect(errors,
                    Near(z.cx, (col + 0.5f) * zoneW) && Near(z.cy, (row + 0.5f) * zoneH),
                    $"Zone {i} ({ZoneLayout.ZoneOrder[i]}) centre ({z.cx:F3}, {z.cy:F3}) is not its grid-cell centre.");

                totalArea += z.area;
            }

            Expect(errors, Mathf.Abs(totalArea - cfg.width * cfg.depth) < 0.01f,
                $"Zone areas sum to {totalArea:F3} m², room is {cfg.width * cfg.depth:F3} m².");

            // Appliances: unique ids F1..F6 / L1..L6, each Fk/Lk inside zone Zk.
            CheckApplianceSet(errors, cfg, "F", cfg.fans.ConvertAll(f => (f.id, f.x, f.y)));
            CheckApplianceSet(errors, cfg, "L", cfg.lights.ConvertAll(l => (l.id, l.x, l.y)));

            return errors;
        }

        /// <summary>Config checks plus checks on the instantiated scene objects.</summary>
        public static List<string> CheckScene(
            RoomConfig cfg,
            FanObject[] fans,
            LightObject[] lights,
            ZoneHeatmap heatmap)
        {
            var errors = CheckConfig(cfg);

            if (errors.Count > 0)
                return errors;

            CheckObjects(errors, cfg, "Fan", fans,
                i => (cfg.fans[i].id, cfg.fans[i].x, cfg.fans[i].y));

            CheckObjects(errors, cfg, "Light", lights,
                i => (cfg.lights[i].id, cfg.lights[i].x, cfg.lights[i].y));

            // Heatmap: exactly one quad per zone, centred on the zone.
            if (heatmap == null)
            {
                errors.Add("Zone heatmap missing.");
            }
            else
            {
                var cells = new List<Transform>();

                foreach (Transform child in heatmap.transform)
                    if (child.name.StartsWith("HeatmapZone_"))
                        cells.Add(child);

                Expect(errors, cells.Count == 6, $"Heatmap cells = {cells.Count}, expected 6.");

                for (int i = 0; i < 6; i++)
                {
                    var cell = heatmap.transform.Find("HeatmapZone_" + i);
                    var z = cfg.zones[i];

                    if (cell == null)
                    {
                        errors.Add($"Heatmap cell {i} ({ZoneLayout.ZoneOrder[i]}) missing.");
                        continue;
                    }

                    var p = cell.localPosition;
                    Expect(errors, Near(p.x, z.cx) && Near(p.z, z.cy),
                        $"Heatmap cell {i} ({ZoneLayout.ZoneOrder[i]}) at ({p.x:F3}, {p.z:F3}), " +
                        $"expected ({z.cx:F3}, {z.cy:F3}).");
                }
            }

            // Single /step client rule: one manager, one API client in the scene.
            int managers = Object.FindObjectsByType<SRACEManager>(FindObjectsSortMode.None).Length;
            int clients = Object.FindObjectsByType<SRACEApiClient>(FindObjectsSortMode.None).Length;

            Expect(errors, managers == 1, $"SRACEManager instances = {managers}, expected 1.");
            Expect(errors, clients == 1,
                $"SRACEApiClient instances = {clients}, expected 1 (only one client may POST /step).");

            // Room root at the world origin: the CCTV calibration and the
            // vision service assume room (x, y) == world (x, z).
            var room = GameObject.Find("Classroom");
            Expect(errors, room != null && room.transform.position == Vector3.zero &&
                           room.transform.rotation == Quaternion.identity,
                "Classroom root must sit at the world origin with no rotation.");

            errors.AddRange(CheckCctv(cfg));

            return errors;
        }

        /// <summary>
        /// VirtualCCTV checks (usable in Play mode and from the editor): exactly
        /// one, never the main camera, full-frame, blind to ViewerOnly, and a
        /// calibration file that matches its current pose.
        /// </summary>
        public static List<string> CheckCctv(RoomConfig cfg)
        {
            var errors = new List<string>();

            Expect(errors, ViewLayers.ViewerOnly >= 0,
                $"Layer '{ViewLayers.ViewerOnlyName}' is not defined (ProjectSettings/TagManager.asset).");

            var all = Object.FindObjectsByType<VirtualCCTV>(FindObjectsSortMode.None);

            if (all.Length != 1)
            {
                errors.Add($"VirtualCCTV instances = {all.Length}, expected 1 " +
                           "(SRACE > Vision > Create or Reset VirtualCCTV).");
                return errors;
            }

            var cctv = all[0];
            var cam = cctv.Camera;

            Expect(errors, !cctv.CompareTag("MainCamera") && Camera.main != cam,
                "VirtualCCTV must not be the main camera.");
            Expect(errors, !cam.enabled, "VirtualCCTV camera must be disabled (renders on demand only).");
            Expect(errors, cam.rect == new Rect(0f, 0f, 1f, 1f), "VirtualCCTV must render the full frame.");
            Expect(errors, cam.targetTexture != null &&
                           cam.targetTexture.width == cctv.width && cam.targetTexture.height == cctv.height,
                "VirtualCCTV must render into its own RenderTexture of the configured size.");

            int layer = ViewLayers.ViewerOnly;
            Expect(errors, layer < 0 || (cam.cullingMask & (1 << layer)) == 0,
                "VirtualCCTV must not render the ViewerOnly layer.");

            if (cfg != null && !cctv.CheckCalibration(cfg.width, cfg.depth))
                errors.Add("VirtualCCTV " + cctv.CalibrationMessage);

            return errors;
        }

        /// <summary>One line per zone: label, index, grid cell, centre, appliances above it.</summary>
        public static string DescribeLayout(RoomConfig cfg)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[SRACE-v3] Zone layout (Unity x = config x, Unity z = config y):");

            for (int i = 0; i < cfg.zones.Count && i < ZoneLayout.ZoneOrder.Length; i++)
            {
                var z = cfg.zones[i];
                string label = ZoneLayout.ZoneOrder[i];

                sb.AppendLine(
                    $"  {label}  index {i}  row {z.row} col {z.col}  " +
                    $"x {z.xMin:F2}-{z.xMax:F2}  z {z.yMin:F2}-{z.yMax:F2}  " +
                    $"centre ({z.cx:F2}, {z.cy:F2})  " +
                    $"appliances: {AppliancesIn(cfg, z)}");
            }

            return sb.ToString();
        }

        // ------------------------------------------------------------

        private static void CheckApplianceSet(
            List<string> errors,
            RoomConfig cfg,
            string prefix,
            List<(string id, float x, float y)> items)
        {
            var seen = new HashSet<string>();

            foreach (var (id, x, y) in items)
            {
                if (!seen.Add(id))
                {
                    errors.Add($"Duplicate appliance id {id}.");
                    continue;
                }

                if (id == null || id.Length != 2 || id[0].ToString() != prefix ||
                    id[1] < '1' || id[1] > '6')
                {
                    errors.Add($"Unexpected appliance id {id}, expected {prefix}1-{prefix}6.");
                    continue;
                }

                string zoneLabel = "Z" + id[1];
                int zoneIndex = System.Array.IndexOf(ZoneLayout.ZoneOrder, zoneLabel);
                var z = cfg.zones[zoneIndex];

                Expect(errors,
                    x >= z.xMin && x <= z.xMax && y >= z.yMin && y <= z.yMax,
                    $"{id} at ({x:F2}, {y:F2}) is not inside {zoneLabel} " +
                    $"(x {z.xMin:F2}-{z.xMax:F2}, y {z.yMin:F2}-{z.yMax:F2}).");
            }
        }

        private static void CheckObjects<T>(
            List<string> errors,
            RoomConfig cfg,
            string kind,
            T[] objects,
            System.Func<int, (string id, float x, float y)> expected) where T : Component
        {
            if (objects == null)
            {
                errors.Add($"{kind} objects not spawned.");
                return;
            }

            Expect(errors, objects.Length == 6, $"{kind} objects = {objects.Length}, expected 6.");

            for (int i = 0; i < objects.Length && i < 6; i++)
            {
                var (id, x, y) = expected(i);
                var obj = objects[i];

                if (obj == null)
                {
                    errors.Add($"{kind} {id} object is null.");
                    continue;
                }

                Expect(errors, obj.gameObject.name == kind + "_" + id,
                    $"{kind} slot {i} is '{obj.gameObject.name}', expected '{kind}_{id}'.");

                var p = obj.transform.localPosition;
                Expect(errors,
                    Near(p.x, x) && Near(p.y, cfg.ceilingHeight) && Near(p.z, y),
                    $"{kind} {id} at ({p.x:F3}, {p.y:F3}, {p.z:F3}), " +
                    $"expected ({x:F3}, {cfg.ceilingHeight:F3}, {y:F3}).");
            }
        }

        private static string AppliancesIn(RoomConfig cfg, Zone z)
        {
            var ids = new List<string>();

            foreach (var f in cfg.fans)
                if (f.x >= z.xMin && f.x <= z.xMax && f.y >= z.yMin && f.y <= z.yMax)
                    ids.Add(f.id);

            foreach (var l in cfg.lights)
                if (l.x >= z.xMin && l.x <= z.xMax && l.y >= z.yMin && l.y <= z.yMax)
                    ids.Add(l.id);

            return ids.Count > 0 ? string.Join(", ", ids) : "none";
        }

        private static bool Near(float a, float b) => Mathf.Abs(a - b) <= Tolerance;

        private static void Expect(List<string> errors, bool condition, string message)
        {
            if (!condition)
                errors.Add(message);
        }
    }
}
