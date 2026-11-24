using MrdLevelEditor.Editor;
using MrdLevelEditor.Formats;

namespace MrdLevelEditor;

// TODO: Maybe remove this
/// <summary>
/// `MrdLevelEditor.exe --build-prefabs OUT.json` : builds default_prefabs.json from the game's own stages. For each
/// entry it takes the record that agrees most with all the others using the same scripts and anime.
/// </summary>
static class PrefabBuilder
{
    sealed record Def(string Name, string Category, string Scripts, string Anime, string Note = "", Func<StageRecord, bool>? Where = null);

    static double ArgOf(StageRecord r, string n)
    {
        for (int a = 0; a < StageRecord.ArgCount; a++) { var (k, v) = r.Arg(0, a); if (k == n) return v; }
        return double.NaN;
    }

    static readonly Def[] Defs =
    {
        new("DreamPower", "Pickups", "DreamPower", "gi3010", "count = how much it is worth.", r => ArgOf(r, "count") == 1),
        new("DreamPower x5", "Pickups", "DreamPower", "gi3010", "count = how much it is worth.", r => ArgOf(r, "count") == 5),
        new("Goal", "Pickups", "Goal", "ui1050"),

        new("Enemy 000 - yellow splat", "Enemies", "Enemy_000", "gi1000", "Walks: set moveX, moveNotes, waitNotes."),
        new("Enemy 001 - red splat", "Enemies", "Enemy_001", "gi1010", "Floats. Set moveX / moveY to make it move."),
        new("Enemy 002 - cactus", "Enemies", "Enemy_002", "gi1020", "Set moveX to make it walk."),
        new("Enemy 003 - falling spike", "Enemies", "Enemy_003", "gi1030", "Set moveX / moveY to make it move."),
        new("Enemy 004 - umbrella flower", "Enemies", "Enemy_004", "gi1040", "maxY = how far it travels."),
        new("Enemy 005 - round chaser", "Enemies", "Enemy_005", "gi1050", "Chases the player. moveSpeed; life in notes (-1 = forever)."),
        new("Enemy 006 - square chaser", "Enemies", "Enemy_006", "gi1060", "Chases the player. moveSpeed; life in notes (-1 = forever)."),
        new("Enemy 007 - splat + sensor", "Enemies", "Enemy_007", "gi1070", "Waits for its sensor area. movePosX / movePosY are WORLD coordinates: set them."),
        new("Enemy 008 - hopping flame", "Enemies", "Enemy_008", "gi1080", "maxY = jump height."),
        new("Enemy 010 - red splat + sensor", "Enemies", "Enemy_010", "gi1010", "Waits for its sensor area."),
        new("Enemy 010 - yellow splat + sensor", "Enemies", "Enemy_010", "gi1070", "Waits for its sensor area."),
        new("Enemy 011 - falling spike + sensor", "Enemies", "Enemy_011", "gi1030", "Waits for its sensor area."),
        new("Enemy 013 - immortal red splat", "Enemies", "Enemy_013", "gi1010"),

        new("Baseball", "Hazards", "Barrel", "gi3100", "termNotes = lifetime in notes (-1 = forever). Rolls and floats on water."),
        new("Fire", "Hazards", "DamageObject", "gi3080", "life in notes (-1 = forever)."),
        new("Laser spike (Stick)", "Hazards", "Stick", "gi3060", "waitNotes / stickNotes / returnNotes."),
        new("Falling battery tube", "Hazards", "FallingObject", "gi3120", "termNotes = lifetime in notes (-1 = forever)."),
        new("Falling girder", "Hazards", "FallingObject", "gi3130", "termNotes = lifetime in notes (-1 = forever)."),
        new("Damage area", "Hazards", "DamageOnTouch", ""),
        new("Death area", "Hazards", "DamageOnTouch+DeathArea", ""),

        new("Falling floor - rock spikes", "Platforms", "FallingScaffold", "gi2090", "vibNotes = shake time, termNotes."),
        new("Falling floor - hanging crate", "Platforms", "FallingScaffold", "gi2100", "vibNotes = shake time, termNotes."),
        new("Falling floor - cheese crate", "Platforms", "FallingScaffold", "gi2120", "vibNotes = shake time, termNotes."),
        new("Falling floor - wooden frame", "Platforms", "FallingScaffold", "gi2130", "vibNotes = shake time, termNotes."),
        new("Falling floor - earth block", "Platforms", "FallingScaffold", "gi2140", "vibNotes = shake time, termNotes."),
        new("Falling floor - metal frame", "Platforms", "FallingScaffold", "gi2150", "vibNotes = shake time, termNotes."),
        new("Moving floor - vine", "Platforms", "MoveFloor", "gi2170", "moveX / moveY = distance, moveNotes = duration."),
        new("Moving floor - hook", "Platforms", "MoveFloor", "gi2180", "moveX / moveY = distance, moveNotes = duration."),
        new("Moving floor - hanging slab", "Platforms", "MoveFloor", "gi2030", "moveX / moveY = distance, moveNotes = duration."),
        new("Step-on floor - hook", "Platforms", "MoveFloorStepOn", "gi2180", "Moves when stood on."),
        new("Step-on floor - cheese slab", "Platforms", "MoveFloorStepOn", "gi2040", "Moves when stood on."),
        new("Step-on floor - rock", "Platforms", "MoveFloorStepOn", "gi2020", "Moves when stood on."),
        new("Sinking lamp", "Platforms", "SinkingFloorR", "gi2060", "Set gimmickID to its partner lamp."),
        new("On/off cheese floor", "Platforms", "OnOffGround", "gi2070", "onNotes / offNotes; initState."),
        new("Conveyor", "Platforms", "Conveyor", "gi3090", "moveSpeed; negative = left."),
        new("Breakable floor", "Platforms", "BreakFloor", "gi2010"),
        new("Floating plank", "Platforms", "FloatObject", "gi2110"),
        new("Door - red pillar", "Platforms", "Door", "gi3040"),
        new("Door - stone pillar", "Platforms", "Door", "gi3050"),

        new("Wind - lift (infinite jump)", "Wind and water", "WindBlow", "gi3180", "", r => ArgOf(r, "infiniteJump") == 1),
        new("Wind - push", "Wind and water", "WindBlow", "gi3180", "speedX sets the push; negative = left.", r => ArgOf(r, "infiniteJump") == 0),
        new("Water - rises and falls", "Wind and water", "Water_UpDown", "gi3300"),
        new("Water - switched", "Wind and water", "Water_Switch", "gi3300"),
        new("Water control area", "Wind and water", "WaterControl", "", "Set waterId to the water it controls."),

        new("Camera offset area", "Areas", "CameraSetOffset", "", "posX / posY / zoom while the player is inside."),
        new("Camera shake area", "Areas", "CameraQuake", ""),
        new("Respawner", "Areas", "GimmickRevivalID", "", "Set gimmickID (what to create) and posID (where)."),
        new("Spawn on touch", "Areas", "GimmickMakerOnTouchID", "", "Set gimmickID (what to create) and posID (where)."),
        new("Delete on touch", "Areas", "GimmickDeleteOnTouch", "", "Set gimmickID to the object to remove."),
        new("State change sensor", "Areas", "StateChangeSensor", "", "Set gimmickId to the target object."),
        new("Skate area", "Areas", "SkateOnTouch", ""),
        new("Cutscene on touch", "Areas", "CallDemoOnTouch", "", "Set demoId."),
        new("Set action stage", "Areas", "SetActionStage", ""),
    };

    public static int Run(string outFile)
    {
        var log = new List<string>();
        var all = new List<(StageFile St, StageRecord R, string Key)>();
        foreach (var f in Directory.GetFiles(GamePaths.MapDir, "Stage*.dat").OrderBy(f => f))
        {
            if (Path.GetFileName(f) == "Stage0102.dat") continue;       // modded copy
            var st = StageFile.Load(f);
            foreach (var r in st.Records) all.Add((st, r, string.Join("+", r.ScriptNames())));
        }
        var made = new List<Prefab>();
        foreach (var d in Defs)
        {
            var cand = all.Where(x => x.Key == d.Scripts && x.R.AnimeName == d.Anime && (d.Where == null || d.Where(x.R))).ToList();
            bool sensor = d.Name.EndsWith("sensor") && d.Category == "Enemies";
            StageRecord? Partner((StageFile St, StageRecord R, string Key) x) => x.St.Records.FirstOrDefault(q => q.Id == ArgOf(x.R, "sensorId") && q.Id > 2);
            if (sensor) cand = cand.Where(x => Partner(x) != null).ToList();
            if (cand.Count == 0) { log.Add($"NO SAMPLE: {d.Name}"); continue; }
            var best = cand[Typical(cand.Select(x => x.R).ToList())];
            var recs = new List<StageRecord> { best.R.Clone() };
            if (sensor) recs.Add(Partner(best)!.Clone());
            Finish(recs);
            made.Add(Prefab.From(d.Name, d.Category, d.Note, recs));
            log.Add($"{d.Name}: {cand.Count} samples, stage {best.St.StageNumber} id {best.R.Id}");
        }
        foreach (var (name, body) in new[] { ("Solid area", 0), ("One-way area", 4), ("Sensor area", 2) })
        {
            var cand = all.Where(x => x.Key == "" && x.R.AnimeName == "" && x.R.Kind == 2 && x.R.BodyType == body && x.R.HasQuad).Select(x => x.R).ToList();
            if (cand.Count == 0) { log.Add($"NO SAMPLE: {name}"); continue; }
            var r = cand[Typical(cand)].Clone();
            r.SetCorner(0, 0, 0); r.SetCorner(1, 0, 256); r.SetCorner(2, 512, 0); r.SetCorner(3, 512, 256);
            r.Rotation = 0;
            var recs = new List<StageRecord> { r };
            Finish(recs);
            made.Add(Prefab.From(name, "Areas", "Plain area with no script.", recs));
            log.Add($"{name}: {cand.Count} samples");
        }
        PrefabLibrary.WriteDefaults(outFile, made);
        File.WriteAllLines(outFile + ".log", log);
        return log.Any(l => l.StartsWith("NO SAMPLE")) ? 1 : 0;
    }

    /// <summary>Clear references to records outside the prefab and make everything spawn with the stage.</summary>
    static void Finish(List<StageRecord> recs)
    {
        var inside = recs.Select(r => r.Id).ToHashSet();
        foreach (var r in recs)
        {
            RecordOps.ForEachRef(r, id => inside.Contains(id) ? id : 0);
            r.SpawnOnLoad = true;
        }
    }

    /// <summary>Index of the record whose bytes agree most with the rest, ignoring identity, position and ID references.</summary>
    static int Typical(List<StageRecord> recs)
    {
        var rows = recs.Select(r =>
        {
            var c = r.Clone();
            c.Id = 0; c.Stage = 0; c.X = 0; c.Y = 0;
            RecordOps.ForEachRef(c, _ => 0);
            return c.Data;
        }).ToList();
        var score = new long[rows.Count];
        for (int b = 0; b < StageRecord.Size; b++)
        {
            var hist = new int[256];
            foreach (var row in rows) hist[row[b]]++;
            for (int i = 0; i < rows.Count; i++) score[i] += hist[rows[i][b]];
        }
        return Array.IndexOf(score, score.Max());
    }
}
