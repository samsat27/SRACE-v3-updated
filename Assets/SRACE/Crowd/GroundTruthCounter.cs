// GroundTruthCounter.cs: the one counting rule for the hidden crowd's true
// per-zone occupancy, shared by the ground-truth logger, the sidebar's
// evaluation-only line and offline capture tools.
//
// A seated (or settling) student counts in their seat's zone; any other
// student counts in the zone containing their position; students in the
// corridor are "outside". Never sent to the backend or the vision service.

using UnityEngine;
using SRACE.Core;

namespace SRACE.Crowd
{
    public struct GroundTruthCounts
    {
        /// <summary>Counts by label: index 0 = Z1 ... index 5 = Z6.</summary>
        public int[] byLabel;
        public int seated;
        public int walking;
        public int outside;

        public int Total
        {
            get
            {
                int total = 0;
                foreach (int n in byLabel)
                    total += n;
                return total;
            }
        }
    }

    public static class GroundTruthCounter
    {
        public static GroundTruthCounts Count(CrowdScheduler scheduler)
        {
            var counts = new GroundTruthCounts { byLabel = new int[6] };

            if (scheduler == null || scheduler.Seats == null)
                return counts;

            float w = scheduler.Seats.width;
            float d = scheduler.Seats.depth;

            foreach (var agent in scheduler.ActiveAgents)
            {
                int label = LabelIndexOf(agent, w, d, out bool seated);

                if (label < 0)
                {
                    counts.outside++;
                    continue;
                }

                if (seated)
                    counts.seated++;
                else
                    counts.walking++;

                counts.byLabel[label]++;
            }

            return counts;
        }

        /// <summary>Label index (0 = Z1 .. 5 = Z6) an agent counts in, or -1 outside the room.</summary>
        public static int LabelIndexOf(StudentAgent agent, float width, float depth, out bool seated)
        {
            int zoneIndex;
            seated = agent.IsSeatedOrSettling && agent.Seat != null;

            if (seated)
                zoneIndex = agent.Seat.zone_index;
            else
                zoneIndex = ZoneIndexAt(agent.transform.position, width, depth);

            if (zoneIndex < 0)
                return -1;

            return ZoneLayout.ZoneOrder[zoneIndex][1] - '1';
        }

        /// <summary>Backend zone index (3 rows x 2 cols, row-major) for a point, or -1 outside the room.</summary>
        public static int ZoneIndexAt(Vector3 p, float width, float depth)
        {
            if (p.x < 0f || p.x >= width || p.z < 0f || p.z >= depth)
                return -1;

            int col = Mathf.Min(1, (int)(p.x / (width / 2f)));
            int row = Mathf.Min(2, (int)(p.z / (depth / 3f)));

            return row * 2 + col;
        }

        /// <summary>"Z1 n  |  Z2 n  |  Z3 n" style line for labels first..last (1-based).</summary>
        public static string Line(int[] byLabel, int first, int last)
        {
            var parts = new string[last - first + 1];

            for (int n = first; n <= last; n++)
                parts[n - first] = "Z" + n + " " + byLabel[n - 1];

            return string.Join("  |  ", parts);
        }
    }
}
