// CharacterMaterials.cs: textures and materials for Mixamo "FBX for Unity"
// characters in Characters/SetA|Set A and SetB|Set B.
//
// Mixamo embeds the textures inside the FBX. With the default (embedded)
// material import, Unity's materials end up untextured (white/grey). For each
// character FBX this:
//   1. extracts the embedded textures into <set folder>/Textures/
//      (normal maps marked as Normal Map),
//   2. switches the model to external materials, named
//      "<model>-<material>" in <set folder>/Materials/ so two characters can
//      never share a material, with textures found by name,
//   3. fixes every material: Built-in Standard shader, albedo texture with a
//      white tint (never black), normal map enabled, opaque (or alpha cutout
//      for hair/lashes whose albedo has alpha) instead of transparent.
//
// Runs automatically after a character FBX is imported in the Editor (see
// CharacterImportPostprocessor) and from SRACE > Rebuild Characters / batch.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SRACE.EditorTools
{
    public static class CharacterMaterials
    {
        public struct Report
        {
            public string character;
            public int materials;
            public int withAlbedo;
            public int withNormal;
            public List<string> untextured;
        }

        public static string TextureDir(string fbxPath) =>
            Path.GetDirectoryName(fbxPath).Replace('\\', '/') + "/Textures";

        public static bool IsCharacterModel(string fbxPath)
        {
            var kind = CharacterImportPostprocessor.Classify(fbxPath);
            return kind == CharacterImportPostprocessor.Kind.SetA || kind == CharacterImportPostprocessor.Kind.SetB;
        }

        /// <summary>Stamp in the importer's userData once a model has been set up.</summary>
        public const string DoneStamp = "srace-materials-v1";

        /// <summary>True if the model was already set up (stamp + external materials).</summary>
        public static bool IsDone(string fbxPath)
        {
            var importer = AssetImporter.GetAtPath(fbxPath) as ModelImporter;

            return importer != null &&
                   importer.materialLocation == ModelImporterMaterialLocation.External &&
                   importer.userData == DoneStamp;
        }

        /// <summary>Extract textures, switch to external materials, fix them. Returns the report.</summary>
        public static Report Setup(string fbxPath, bool force)
        {
            var importer = (ModelImporter)AssetImporter.GetAtPath(fbxPath);
            string texDir = TextureDir(fbxPath);

            // 1. Extract embedded textures (needs the embedded material location).
            if (force || importer.materialLocation != ModelImporterMaterialLocation.External)
            {
                // External materials are never overwritten by Unity: drop this
                // model's old ones so they are regenerated with the textures.
                string matDir = Path.GetDirectoryName(fbxPath).Replace('\\', '/') + "/Materials";
                string prefix = Path.GetFileNameWithoutExtension(fbxPath) + "-";

                if (AssetDatabase.IsValidFolder(matDir))
                    foreach (var p in AssetDatabase.FindAssets("t:Material", new[] { matDir })
                                 .Select(AssetDatabase.GUIDToAssetPath)
                                 .Where(p => Path.GetFileName(p).StartsWith(prefix))
                                 .ToList())
                        AssetDatabase.DeleteAsset(p);

                if (importer.materialLocation != ModelImporterMaterialLocation.InPrefab)
                {
                    importer.materialLocation = ModelImporterMaterialLocation.InPrefab;
                    importer.SaveAndReimport();
                }

                Directory.CreateDirectory(texDir);

                if (!importer.ExtractTextures(texDir))
                    Debug.LogWarning("[SRACE-v3] " + fbxPath + ": no embedded textures extracted.");

                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                MarkNormalMaps(texDir);
            }

            // 2. External materials, unique per model, textures searched by name.
            if (importer.materialLocation != ModelImporterMaterialLocation.External ||
                importer.materialName != ModelImporterMaterialName.BasedOnModelNameAndMaterialName)
            {
                importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
                importer.materialLocation = ModelImporterMaterialLocation.External;
                importer.materialName = ModelImporterMaterialName.BasedOnModelNameAndMaterialName;
                importer.materialSearch = ModelImporterMaterialSearch.Local;
                importer.SaveAndReimport();
            }

            // 3. Fix every material.
            var report = new Report
            {
                character = Path.GetFileNameWithoutExtension(fbxPath),
                untextured = new List<string>()
            };

            var textures = AssetDatabase.FindAssets("t:Texture2D", new[] { texDir })
                .Select(AssetDatabase.GUIDToAssetPath)
                .ToList();

            foreach (var mat in Materials(fbxPath))
            {
                FixMaterial(mat, textures);

                report.materials++;

                if (mat.mainTexture != null)
                    report.withAlbedo++;
                else
                    report.untextured.Add(mat.name);

                if (mat.GetTexture("_BumpMap") != null)
                    report.withNormal++;
            }

            if (importer.userData != DoneStamp)
            {
                importer.userData = DoneStamp;
                importer.SaveAndReimport(); // materials are external, so they are kept
            }

            AssetDatabase.SaveAssets();
            return report;
        }

        /// <summary>The distinct materials the model's renderers use.</summary>
        public static List<Material> Materials(string fbxPath)
        {
            var model = AssetDatabase.LoadAssetAtPath<GameObject>(fbxPath);

            if (model == null)
                return new List<Material>();

            return model.GetComponentsInChildren<Renderer>(true)
                .SelectMany(r => r.sharedMaterials)
                .Where(m => m != null)
                .Distinct()
                .ToList();
        }

        private static void MarkNormalMaps(string texDir)
        {
            foreach (var path in AssetDatabase.FindAssets("t:Texture2D", new[] { texDir }).Select(AssetDatabase.GUIDToAssetPath))
            {
                var ti = AssetImporter.GetAtPath(path) as TextureImporter;

                if (ti == null)
                    continue;

                string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
                bool normal = n.Contains("normal");

                if (normal && ti.textureType != TextureImporterType.NormalMap)
                {
                    ti.textureType = TextureImporterType.NormalMap;
                    ti.SaveAndReimport();
                }
            }
        }

        private static void FixMaterial(Material mat, List<string> textures)
        {
            var albedo = mat.HasProperty("_MainTex") ? mat.GetTexture("_MainTex") : null;
            var normal = mat.HasProperty("_BumpMap") ? mat.GetTexture("_BumpMap") : null;

            // Fallback when the importer did not link a texture: match by name.
            if (albedo == null)
                albedo = FindTexture(mat.name, textures, "diffuse", "albedo", "basecolor", "color");

            if (normal == null)
                normal = FindTexture(mat.name, textures, "normal");

            if (mat.shader == null || mat.shader.name != "Standard")
                mat.shader = Shader.Find("Standard");

            mat.SetTexture("_MainTex", albedo);
            mat.color = Color.white; // Mixamo often stores a black diffuse colour

            if (normal != null)
            {
                mat.SetTexture("_BumpMap", normal);
                mat.SetFloat("_BumpScale", 1f);
                mat.EnableKeyword("_NORMALMAP");
            }
            else
            {
                mat.DisableKeyword("_NORMALMAP");
            }

            mat.SetFloat("_Metallic", 0f);
            mat.SetFloat("_Glossiness", 0.25f);
            mat.SetColor("_EmissionColor", Color.black);
            mat.DisableKeyword("_EMISSION");

            string n = mat.name.ToLowerInvariant();
            bool hairLike = n.Contains("hair") || n.Contains("lash") || n.Contains("brow");

            if (hairLike && HasAlpha(albedo))
                SetCutout(mat);
            else
                SetOpaque(mat);

            EditorUtility.SetDirty(mat);
        }

        /// <summary>
        /// Pick a texture for a material by name. Mixamo materials are named
        /// e.g. "Ch42_body" / "Remy_Hair" and textures "Ch42_1001_Diffuse" /
        /// "Remy_Hair_Diffuse": prefer a texture sharing the material's
        /// leading token and its body-part word, else the first match.
        /// </summary>
        private static Texture FindTexture(string materialName, List<string> textures, params string[] kinds)
        {
            string mat = materialName.ToLowerInvariant();
            int dash = mat.IndexOf('-');
            if (dash >= 0)
                mat = mat.Substring(dash + 1); // strip "<model>-"

            var tokens = mat.Split('_', ' ', '.').Where(t => t.Length > 1).ToArray();

            var candidates = textures
                .Where(p => kinds.Any(k => Path.GetFileNameWithoutExtension(p).ToLowerInvariant().Contains(k)))
                .ToList();

            if (candidates.Count == 0)
                return null;

            string best = candidates
                .OrderByDescending(p => tokens.Count(t => Path.GetFileNameWithoutExtension(p).ToLowerInvariant().Contains(t)))
                .ThenBy(p => p, System.StringComparer.Ordinal)
                .First();

            return AssetDatabase.LoadAssetAtPath<Texture2D>(best);
        }

        private static bool HasAlpha(Texture tex)
        {
            if (tex == null)
                return false;

            var ti = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(tex)) as TextureImporter;
            return ti != null && ti.DoesSourceTextureHaveAlpha();
        }

        private static void SetOpaque(Material m)
        {
            m.SetFloat("_Mode", 0f);
            m.SetOverrideTag("RenderType", "");
            m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
            m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.Zero);
            m.SetInt("_ZWrite", 1);
            m.DisableKeyword("_ALPHATEST_ON");
            m.DisableKeyword("_ALPHABLEND_ON");
            m.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            m.renderQueue = -1;
        }

        private static void SetCutout(Material m)
        {
            m.SetFloat("_Mode", 1f);
            m.SetOverrideTag("RenderType", "TransparentCutout");
            m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
            m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.Zero);
            m.SetInt("_ZWrite", 1);
            m.SetFloat("_Cutoff", 0.5f);
            m.EnableKeyword("_ALPHATEST_ON");
            m.DisableKeyword("_ALPHABLEND_ON");
            m.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.AlphaTest;
        }

        // ------------------------------------------------------------

        /// <summary>Set up every character FBX and log a table.</summary>
        public static List<Report> SetupAll(bool force)
        {
            var reports = new List<Report>();

            foreach (var path in AssetDatabase.FindAssets("t:Model", new[] { "Assets/SRACE/Characters" })
                         .Select(AssetDatabase.GUIDToAssetPath)
                         .Where(IsCharacterModel)
                         .OrderBy(p => p, System.StringComparer.Ordinal))
            {
                reports.Add(Setup(path, force));
            }

            LogTable(reports);
            return reports;
        }

        public static void LogTable(List<Report> reports)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[SRACE-v3] Character materials:");
            sb.AppendLine("  character        materials  albedo  normal  textures assigned");

            foreach (var r in reports)
            {
                bool all = r.materials > 0 && r.withAlbedo == r.materials;
                sb.AppendLine($"  {r.character,-16} {r.materials,9}  {r.withAlbedo,6}  {r.withNormal,6}  " +
                              (all ? "yes" : "NO (" + string.Join(", ", r.untextured) + ")"));
            }

            Debug.Log(sb.ToString());
        }
    }
}
