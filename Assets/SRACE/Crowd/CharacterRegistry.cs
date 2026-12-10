// CharacterRegistry.cs: character models grouped into set A and set B.
//
// Set A is reserved for synthetic YOLO training (phase 5); set B is held
// out for test and for the demo/evaluation scenarios. The asset is
// refreshed automatically by SRACE.EditorTools.CharacterPipeline from
// Assets/SRACE/Characters/SetA|Set A and SetB|Set B. Animation clips live in
// Characters/Animations and are never part of a set.

using System.Collections.Generic;
using UnityEngine;

namespace SRACE.Crowd
{
    public enum CharacterSet
    {
        Placeholder,
        A,
        B
    }

    [CreateAssetMenu(menuName = "SRACE/Character Registry", fileName = "CharacterRegistry")]
    public class CharacterRegistry : ScriptableObject
    {
        /// <summary>
        /// Generated, git-ignored location. The registry is rebuilt from the
        /// FBX files present, so scenes never store a reference to it.
        /// </summary>
        public const string AssetPath = "Assets/SRACE/Characters/CharacterRegistry.asset";

        public List<GameObject> setA = new List<GameObject>();
        public List<GameObject> setB = new List<GameObject>();

        [Tooltip("Walk / StandToSit / SittingIdle / SitToStand controller.")]
        public RuntimeAnimatorController studentController;

        [Tooltip("True only if all four animation clips were found.")]
        public bool clipsComplete;

        public List<string> missingClips = new List<string>();

        public List<GameObject> Models(CharacterSet set)
        {
            switch (set)
            {
                case CharacterSet.A: return setA;
                case CharacterSet.B: return setB;
                default: return null;
            }
        }

        /// <summary>Why a set cannot be used (null if it can).</summary>
        public string Unusable(CharacterSet set)
        {
            if (set == CharacterSet.Placeholder)
                return "scenario asks for placeholders";

            var models = Models(set);

            if (models == null || models.Count == 0)
                return "character set " + set + " is empty";

            if (studentController == null)
                return "student Animator controller missing";

            if (!clipsComplete)
                return "animation clips missing: " + string.Join(", ", missingClips);

            return null;
        }
    }
}
