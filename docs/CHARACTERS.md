# Characters and animations (Mixamo)

The crowd simulation uses Mixamo characters and animations. They are **not in
this repository**: Mixamo assets may not be redistributed and the repo is
public. Everything under `Assets/SRACE/Characters/` except its README is
git-ignored. Download the files below yourself and drop them in. Without them
the students are drawn as simple placeholder figures, and everything else
still works.

## Character sets

The sets keep synthetic YOLO training and testing apart. **Set A** is for
training (phase 5). **Set B** is held out: it's used for the test split and
for the demo/evaluation scenarios (`regular_lecture`, `sparse_lab`,
`break_and_return`). Never move a character between sets.

The Mixamo IDs below come from the texture and material names inside each
FBX. The file names themselves are only `SetA_student1` and so on. Mixamo
shows a display name for each character in its browser; fill in the last
column when you have it.

### Set A: `Assets/SRACE/Characters/Set A/` (5 characters)

| File | Mixamo ID (from the embedded textures) | Mixamo display name |
|---|---|---|
| `SetA_student1.fbx` | Remy (`Remy_Body_Diffuse` …) | Remy |
| `SetA_student2.fbx` | Ch42 (`Ch42_1001_Diffuse` …) | _fill in_ |
| `SetA_student3.fbx` | Ch38 (`Ch38_1001_Diffuse` …) | _fill in_ |
| `SetA_student4.fbx` | Ch31 (`Ch31_1001_Diffuse` …) | _fill in_ |
| `SetA_student5.fbx` | Ch22 (`Ch22_1001_Diffuse` …) | _fill in_ |

### Set B: `Assets/SRACE/Characters/Set B/` (3 characters)

| File | Mixamo ID (from the embedded textures) | Mixamo display name |
|---|---|---|
| `SetB_student1.fbx` | Ch21 (`Ch21_1001_Diffuse` …) | _fill in_ |
| `SetB_student2.fbx` | Ch06 (`Ch06_1001_Diffuse` …) | _fill in_ |
| `SetB_student3.fbx` | Ch01 (`Ch01_1001_Diffuse` …) | _fill in_ |

The folder may be spelled `Set A` or `SetA`, in any case and with spaces,
`_` or `-`. The file names inside are free; the folder decides the set. An
FBX anywhere else under `Characters/` is excluded with a warning.

**Download settings for characters:** Format **FBX for Unity (.fbx)**, Pose
**T-pose**.

## Animations: `Assets/SRACE/Characters/Animations/`

Clips are identified by **file name** (every Mixamo clip is internally called
`mixamo.com`), so use exactly these names:

| File | Mixamo animation | Notes |
|---|---|---|
| `Walking.fbx` | Walking | tick **In Place**; loops |
| `Sitting Idle.fbx` | Sitting Idle | loops |
| `Stand To Sit.fbx` | Stand To Sit | plays once |
| `Sit To Stand.fbx` | Sit To Stand | plays once |

**Download settings for animations:** Format **FBX for Unity (.fbx)**, Skin
**Without Skin**, Frames per second **30**. For Walking, tick **In Place**.

## What happens on import

You don't need to change any import settings. When an FBX lands in these
folders, `CharacterImportPostprocessor` and `CharacterPipeline` do the
following automatically in the Editor:

- **Rig:** set to Humanoid, with the avatar created from the model.
- **Animation clips:** each one is renamed to its file name. Walking and
  Sitting Idle loop. Root motion is baked into the pose.
- **Character textures:** extracted into `<set>/Textures/`. Each material
  becomes an external Standard material in `<set>/Materials/`, named
  `<model>-<material>`, with its albedo and normal map assigned. Hair uses
  alpha cutout; everything else is opaque.
- **Generated assets:** `CharacterRegistry.asset` (set A / set B lists) and
  `Student.controller` (Walk → StandToSit → SittingIdle → SitToStand → Walk)
  are generated. Both are git-ignored and rebuilt from whatever FBX files are
  present.

To redo everything by hand, use **SRACE > Rebuild Characters**. To run it
headless, close the Editor first:

```powershell
& "C:\Program Files\Unity\Hub\Editor\6000.3.14f1\Editor\Unity.exe" -batchmode -nographics -quit `
  -projectPath C:\Projects\SRACE-v3 `
  -executeMethod SRACE.EditorTools.CharacterPipeline.RebuildAll -logFile Logs\rebuild_characters.log
```

The log ends with a table of each character's material count and whether
every material has a texture. Then run the batch self-check
(`SRACE.EditorTools.SelfCheckBatch.Run`). It fails if a character isn't
Humanoid, sits in both sets, or has an untextured, non-Standard or
transparent material.
