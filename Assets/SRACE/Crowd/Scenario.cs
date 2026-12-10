// Scenario.cs: crowd scenario files (Assets/SRACE/Scenarios/*.json).
//
// Unity-only. Times are crowd (simulated) seconds from scenario start.
//
// Event types:
//   arrive     count (+/- count_jitter) students arrive at t + U(0, spread_s)
//              through the entrance and take a weighted free seat.
//   leave      count (or fraction) of present students leave for good
//              through the exit at t + U(0, spread_s).
//   break      count (or fraction) of present students leave through the
//              entrance and come back to the same seat return_after_s
//              (+ U(0, return_spread_s)) later.
//   leave_all  everyone present leaves through the exit at t + U(0, spread_s);
//              pending arrivals and break returns are cancelled.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace SRACE.Crowd
{
    [Serializable]
    public class SeatPreference
    {
        /// <summary>Weight per desk row, desk_row 0 (front, z = 0) first. Missing rows weigh 1.</summary>
        public float[] row_weights_front_to_back = new float[0];

        /// <summary>Weight per zone in label order Z1..Z6. Missing zones weigh 1.</summary>
        public float[] zone_weights_z1_to_z6 = new float[0];

        public float Weight(Seat s)
        {
            float w = 1f;

            if (row_weights_front_to_back != null && s.desk_row < row_weights_front_to_back.Length)
                w *= row_weights_front_to_back[s.desk_row];

            int label = s.zone != null && s.zone.Length == 2 ? s.zone[1] - '1' : -1;

            if (zone_weights_z1_to_z6 != null && label >= 0 && label < zone_weights_z1_to_z6.Length)
                w *= zone_weights_z1_to_z6[label];

            return Mathf.Max(0f, w);
        }
    }

    [Serializable]
    public class ScenarioEvent
    {
        public string type;
        public float t;
        public int count;
        public int count_jitter;
        public float fraction;
        public float spread_s;
        public float return_after_s;
        public float return_spread_s;
        public string label;
    }

    [Serializable]
    public class Scenario
    {
        public string name;
        public string description;
        public int seed;
        public string character_set = "B";
        public float duration_s;
        public SeatPreference seat_preference = new SeatPreference();
        public List<ScenarioEvent> events = new List<ScenarioEvent>();

        public static Scenario FromJson(string json) => JsonUtility.FromJson<Scenario>(json);

        public CharacterSet Characters
        {
            get
            {
                switch ((character_set ?? "").Trim().ToUpperInvariant())
                {
                    case "A": return CharacterSet.A;
                    case "B": return CharacterSet.B;
                    default: return CharacterSet.Placeholder;
                }
            }
        }
    }
}
