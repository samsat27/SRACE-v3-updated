// CharacterImportPostprocessor.cs: import rules for Mixamo files under
// Assets/SRACE/Characters/.
//
//   Characters/SetA|Set A/*.fbx, SetB|Set B/*.fbx  character models
//       Rig = Humanoid (avatar from this model), no animation import.
//   Characters/Animations/*.fbx                    animation clips
//       Rig = Humanoid. Every Mixamo clip is internally "mixamo.com", so the
//       clip is identified by FBX FILE NAME and renamed to it. Walking and
//       Sitting Idle loop. Root motion is baked into the pose (the
//       NavMeshAgent / seat lerp moves the student, not the clip).
//   Any other FBX under Characters/                excluded (warning only).

using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SRACE.EditorTools
{
    [InitializeOnLoad]
    public class CharacterImportPostprocessor : AssetPostprocessor
    {
        // After every script reload in the Editor: if character FBXs exist but
        // the generated registry/controller do not (fresh clone, deleted
        // files), regenerate them.
        static CharacterImportPostprocessor()
        {
            if (Application.isBatchMode)
                return;

            EditorApplication.delayCall += () =>
            {
                if (AssetDatabase.LoadAssetAtPath<Object>(CharacterPipeline.RegistryPath) != null &&
                    AssetDatabase.LoadAssetAtPath<Object>(CharacterPipeline.ControllerPath) != null)
                    return;

                bool any = AssetDatabase.FindAssets("t:Model", new[] { CharactersRoot.TrimEnd('/') })
                    .Any(g => Classify(AssetDatabase.GUIDToAssetPath(g)) != Kind.None);

                if (any)
                    AfterCharacterImport();
            };
        }

        public const string CharactersRoot = "Assets/SRACE/Characters/";

        public enum Kind
        {
            None,
            SetA,
            SetB,
            Animation,
            Stray
        }

        /// <summary>Clip file names (without .fbx) and whether they loop.</summary>
        public static readonly (string file, bool loop)[] Clips =
        {
            ("Walking", true),
            ("Sitting Idle", true),
            ("Stand To Sit", false),
            ("Sit To Stand", false)
        };

        // Bump to force Unity to reimport the files handled here.
        public override uint GetVersion() => 3;

        public static Kind Classify(string assetPath)
        {
            string p = assetPath.Replace('\\', '/');

            if (!p.StartsWith(CharactersRoot) ||
                !p.EndsWith(".fbx", System.StringComparison.OrdinalIgnoreCase))
                return Kind.None;

            string rest = p.Substring(CharactersRoot.Length);
            int slash = rest.IndexOf('/');

            if (slash < 0)
                return Kind.Stray; // directly in Characters/

            string folder = Normalise(rest.Substring(0, slash));

            switch (folder)
            {
                case "seta": return Kind.SetA;
                case "setb": return Kind.SetB;
                case "animations": return Kind.Animation;
                default: return Kind.Stray;
            }
        }

        private static string Normalise(string folder) =>
            folder.ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");

        private void OnPreprocessModel()
        {
            var kind = Classify(assetPath);

            if (kind == Kind.None)
                return;

            if (kind == Kind.Stray)
            {
                Debug.LogWarning(
                    "[SRACE-v3] " + assetPath + " is not in Characters/SetA, SetB or Animations: " +
                    "excluded from both character sets.");
                return;
            }

            var importer = (ModelImporter)assetImporter;

            importer.animationType = ModelImporterAnimationType.Human;
            importer.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
            importer.importAnimation = kind == Kind.Animation;
        }

        private void OnPreprocessAnimation()
        {
            if (Classify(assetPath) != Kind.Animation)
                return;

            var importer = (ModelImporter)assetImporter;
            string file = Path.GetFileNameWithoutExtension(assetPath);
            bool loop = false;
            bool known = false;

            foreach (var (clipFile, clipLoop) in Clips)
            {
                if (string.Equals(clipFile, file, System.StringComparison.OrdinalIgnoreCase))
                {
                    loop = clipLoop;
                    known = true;
                }
            }

            if (!known)
                Debug.LogWarning("[SRACE-v3] Unrecognised animation file " + assetPath +
                                 " (expected Walking, Sitting Idle, Stand To Sit, Sit To Stand).");

            var defaults = importer.defaultClipAnimations;

            if (defaults == null || defaults.Length == 0)
                return;

            // Mixamo files hold one take ("mixamo.com"); name it after the file.
            var clip = defaults[0];
            clip.name = file;
            clip.loopTime = loop;
            clip.loopPose = loop;
            clip.lockRootRotation = true;
            clip.keepOriginalOrientation = true;
            clip.lockRootHeightY = true;
            clip.keepOriginalPositionY = true;
            clip.lockRootPositionXZ = true;
            clip.keepOriginalPositionXZ = true;

            importer.clipAnimations = new[] { clip };
        }

        private static void OnPostprocessAllAssets(
            string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            // Only FBX changes matter; textures, materials, the registry and the
            // controller generated from them must not retrigger this.
            bool touched = false;

            foreach (var list in new[] { imported, deleted, moved, movedFrom })
                foreach (var p in list)
                    if (Classify(p) != Kind.None)
                        touched = true;

            if (!touched || Application.isBatchMode)
                return; // batch runs call CharacterPipeline.RebuildAll explicitly

            EditorApplication.delayCall -= AfterCharacterImport;
            EditorApplication.delayCall += AfterCharacterImport;
        }

        /// <summary>Textures/materials for new character FBXs, then registry + controller.</summary>
        private static void AfterCharacterImport()
        {
            var reports = new System.Collections.Generic.List<CharacterMaterials.Report>();

            foreach (var guid in AssetDatabase.FindAssets("t:Model", new[] { CharactersRoot.TrimEnd('/') }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);

                if (CharacterMaterials.IsCharacterModel(path) && !CharacterMaterials.IsDone(path))
                    reports.Add(CharacterMaterials.Setup(path, false));
            }

            if (reports.Count > 0)
                CharacterMaterials.LogTable(reports);

            CharacterPipeline.RefreshRegistry();
        }
    }
}
