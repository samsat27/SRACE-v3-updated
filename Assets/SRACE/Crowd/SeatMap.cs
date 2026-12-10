// SeatMap.cs: the seat list of the hidden crowd world.
//
// Stored in Assets/SRACE/Scenarios/seats.json (Unity-only; never under
// Resources/ or config/, never read by the backend). Written by
// SRACE.EditorTools.CrowdWorldBuilder, read by CrowdScheduler.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace SRACE.Crowd
{
    [Serializable]
    public class Seat
    {
        public string id;          // "S01".."S48"
        public string zone;        // camera label "Z1".."Z6"
        public int zone_index;     // backend zone index (ZoneLayout.ZoneOrder)
        public int desk_row;       // 0 = front (z = 0 end) .. n-1 = back
        public float x;            // room coordinates (Unity x)
        public float z;            // room coordinates (Unity z)
        public float facing_deg;   // Unity yaw when seated
        public float approach_x;   // NavMesh point in the aisle next to the seat
        public float approach_z;

        public Vector3 Position => new Vector3(x, 0f, z);
        public Vector3 Approach => new Vector3(approach_x, 0f, approach_z);
    }

    [Serializable]
    public class SeatMap
    {
        public string room;
        public float width;
        public float depth;
        public int desk_rows;
        public List<Seat> seats = new List<Seat>();

        public static SeatMap FromJson(string json) =>
            JsonUtility.FromJson<SeatMap>(json);

        public string ToJson() => JsonUtility.ToJson(this, true);
    }
}
