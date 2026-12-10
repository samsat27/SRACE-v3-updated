// HudLayout.cs: one place that decides where the HUD panels go.
//
// Both overlay panels (PowerHUD and the SRACEApiClient status panel) live in
// a right-hand sidebar. The main camera's viewport is shrunk to the area left
// of the sidebar, so no panel ever covers the room view, whatever the
// Game view size or aspect (16:9, Free Aspect, ...).

using UnityEngine;

namespace SRACE.Environment
{
    public static class HudLayout
    {
        public const float Margin = 8f;
        public const float PowerPanelHeight = 214f;

        public const float MinSidebarWidth = 300f;
        public const float MaxSidebarWidth = 380f;

        /// <summary>Sidebar width in screen pixels.</summary>
        public static float SidebarWidth =>
            Mathf.Min(
                Screen.width,
                Mathf.Clamp(Screen.width * 0.3f, MinSidebarWidth, MaxSidebarWidth)
            );

        /// <summary>Left edge of the sidebar in GUI coordinates.</summary>
        public static float SidebarX => Screen.width - SidebarWidth;

        public static Rect SidebarRect =>
            new Rect(SidebarX, 0f, SidebarWidth, Screen.height);

        public static Rect PowerPanelRect =>
            new Rect(
                SidebarX + Margin,
                Margin,
                SidebarWidth - 2f * Margin,
                PowerPanelHeight
            );

        /// <summary>Height of the bottom panel reserved for the simulated world's own label.</summary>
        public const float WorldPanelHeight = 104f;

        public static Rect StatusPanelRect
        {
            get
            {
                float y = 2f * Margin + PowerPanelHeight;

                return new Rect(
                    SidebarX + Margin,
                    y,
                    SidebarWidth - 2f * Margin,
                    Mathf.Max(80f, Screen.height - y - 2f * Margin - WorldPanelHeight)
                );
            }
        }

        /// <summary>
        /// Bottom of the sidebar, below the status panel. Drawn by code outside
        /// SRACE.Runtime; this class only reserves the space.
        /// </summary>
        public static Rect WorldPanelRect
        {
            get
            {
                var status = StatusPanelRect;

                return new Rect(
                    SidebarX + Margin,
                    status.yMax + Margin,
                    SidebarWidth - 2f * Margin,
                    WorldPanelHeight
                );
            }
        }

        /// <summary>Normalized camera viewport: everything left of the sidebar.</summary>
        public static Rect RoomViewport =>
            new Rect(
                0f,
                0f,
                Mathf.Clamp01(SidebarX / Mathf.Max(1f, Screen.width)),
                1f
            );

        public static void ApplyViewport(Camera cam)
        {
            if (cam == null)
                return;

            Rect target = RoomViewport;

            if (cam.rect != target)
                cam.rect = target;
        }

        /// <summary>True when the mouse is over the sidebar (Input coordinates).</summary>
        public static bool MouseOverSidebar =>
            Input.mousePosition.x >= SidebarX;
    }
}
