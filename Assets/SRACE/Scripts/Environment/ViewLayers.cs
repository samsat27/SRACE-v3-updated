// ViewLayers.cs: which scene objects a camera may see.
//
// "ViewerOnly" (user layer 8, ProjectSettings/TagManager.asset) holds
// visualisation aids for the human viewer: the zone grid lines, the zone
// labels and the occupancy heatmap. The Game view camera renders them; the
// VirtualCCTV never does, so they can neither leak into frames sent to the
// vision service nor feed the backend's own occupancy back into the camera.

using UnityEngine;

namespace SRACE.Environment
{
    public static class ViewLayers
    {
        public const string ViewerOnlyName = "ViewerOnly";

        private static bool warned;

        /// <summary>Layer index of ViewerOnly, or -1 if the layer is not defined.</summary>
        public static int ViewerOnly => LayerMask.NameToLayer(ViewerOnlyName);

        /// <summary>Puts go and all its children on the ViewerOnly layer.</summary>
        public static void SetViewerOnly(GameObject go)
        {
            int layer = ViewerOnly;

            if (layer < 0)
            {
                if (!warned)
                    Debug.LogError("[SRACE-v3] Layer '" + ViewerOnlyName +
                                   "' is missing (ProjectSettings/TagManager.asset); " +
                                   "viewer overlays would be visible to the VirtualCCTV.");
                warned = true;
                return;
            }

            foreach (var t in go.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = layer;
        }
    }
}
