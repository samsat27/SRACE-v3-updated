// ClassroomFixtures.cs: fixed architectural geometry shared by the runtime
// room (door gaps in RoomBuilder) and the editor-built crowd world.
//
// Geometry only. Nothing here may hold occupancy, people, schedules or
// anything else about who is in the room.

namespace SRACE.Environment
{
    public static class ClassroomFixtures
    {
        /// <summary>Both doors are openings in the left wall (x = 0).</summary>
        public const float DoorWidth = 1.0f;
        public const float DoorHeight = 2.1f;

        /// <summary>Gap between the front/back wall and the nearer door edge.</summary>
        public const float DoorInset = 0.3f;

        /// <summary>Corridor outside the left wall, x from -CorridorWidth to 0.</summary>
        public const float CorridorWidth = 1.5f;

        public const float WallThickness = 0.1f;

        /// <summary>Entrance door, near the front of the room (z = 0 end).</summary>
        public static float EntranceZMin(float depth) => DoorInset;
        public static float EntranceZMax(float depth) => DoorInset + DoorWidth;
        public static float EntranceCentreZ(float depth) => DoorInset + DoorWidth / 2f;

        /// <summary>Exit door, near the back of the room (z = depth end).</summary>
        public static float ExitZMin(float depth) => depth - DoorInset - DoorWidth;
        public static float ExitZMax(float depth) => depth - DoorInset;
        public static float ExitCentreZ(float depth) => depth - DoorInset - DoorWidth / 2f;

        /// <summary>True if the room is deep enough for two separate doors.</summary>
        public static bool HasDoors(float depth) =>
            ExitZMin(depth) > EntranceZMax(depth) + 0.5f;
    }
}
