namespace SRACE.Core
{
    /// <summary>
    /// Zone labelling shared with the Python backend.
    ///
    /// Physics index i (row-major: row = i / 2, col = i % 2, with
    /// row 0 at config y = 0, i.e. Unity z = 0) carries the camera
    /// label ZoneOrder[i]. Must match core/occupancy_adapter.py ZONE_ORDER.
    ///
    ///   row 0 (z = 0 end):     Z3 | Z6
    ///   row 1 (middle):        Z2 | Z5
    ///   row 2 (z = depth end): Z1 | Z4
    ///
    /// Geometry only: this class must never hold occupancy, seats or schedules.
    /// </summary>
    public static class ZoneLayout
    {
        public static readonly string[] ZoneOrder =
        {
            "Z3", "Z6", "Z2", "Z5", "Z1", "Z4"
        };
    }
}
