using System.Collections.Generic;
using UnityEngine;

// CARVE RUSH — a snowboard DOWNHILL SLALOM where the core is real slalom racing: you weave a
// serpentine line, rounding each alternating offset gate pole on its mountain-INSIDE side. One input
// = STEER. The twist that makes this its own game (not snow-rush's "drive through a gate opening",
// not powder-panic's "outrun the avalanche"): the TIGHTER you carve to a pole — the closer your inside
// edge shaves it without clipping the flag — the bigger the POWDER SPRAY, the more CARVE score, and the
// more BOOST you bank. A wide, safe pass keeps you alive but scores nothing. Mastery = hugging every
// pole razor-close down the whole run.
//
// Studio identity (built fresh):
//   * CARVE (carve-close-is-fuel): clean inside pass rewards inversely to clearance, PERFECT when you
//     shave the pole; a rising pentatonic zip chains up with consecutive clean carves (CARVE CHAIN).
//   * FEVER: the carve chain fills a BOOST meter; full -> FEVER = score x2 + speed surge + widened FOV
//     + a golden bloom + a spray trail. A wipeout or a missed gate ends it.
//   * ESCALATION: pole spacing tightens and speed ramps, so the same "shave the pole" skill keeps
//     getting sharper; rocks appear later to add real dodging.
//
// Accessibility / "don't die = easy, big score = skill": the LETHAL hazard is only the snow-buried
// ROCKS on the piste — and they are always placed off the guaranteed ideal carve line (a clean path
// always exists; the idle autopilot proves it). MISSING a gate (wrong side / too wide) is a SOFT
// penalty (chain break + a brake tap + a red flash), never death. The opening gates are wide and
// rock-free; the first manual input just takes control with a fresh gentle run.
//
// 100% code-generated for reliable WebGL with engine-code stripping disabled: NO Rigidbody / NO
// colliders. The rider is a pure-Transform lateral integrator; every hit test is arithmetic (pole
// side + rock proximity resolved by a dt-robust swept crossing of the pass line). Juice supplies
// strip-safe FX/BGM. The default scene camera/light are stripped and rebuilt so we never double-light.
public class CarveRush : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__CarveRush");
        go.AddComponent<CarveRush>();
        DontDestroyOnLoad(go);
    }

    // ---- piste geometry ----
    const float HALFX     = 6.5f;   // piste half-width
    const float PLAY_CLAMP= 6.0f;   // rider lateral clamp
    const float POLE_X    = 3.4f;   // pole offset from centre (alternates +/-)
    const float IDEAL_GAP = 1.7f;   // ideal inside-of-pole distance -> weave waypoint = +/-1.7
    const float POLE_RAD  = 0.48f;  // clip/wrong-side threshold (inside this = MISSED)
    const float CARVE_MAX = 2.7f;   // clearance beyond flag over which a pass gives no carve reward
    const float PERFECT_G = 0.55f;  // carve clearance under this = PERFECT
    const float BOARD_HALF= 0.55f;  // rider half-width used for rock overlap
    const float ROCK_HIT  = 0.85f;  // rock lethal radius
    const float ROCK_CLEAR= 2.5f;   // rock is planted at least this far from the ideal line

    // ---- motion / difficulty ----
    const float SPD_BASE  = 20f;
    const float SPD_MAX   = 34f;
    const float SPD_RAMP  = 0.5f;
    const float MAX_LAT   = 11f;    // rider max lateral speed
    const float LAT_ACCEL = 46f;
    const float GAP_BASE  = 27f;    // z-spacing between poles
    const float GAP_MIN   = 18f;
    const float MAX_DT    = 0.05f;
    const float FEVER_DUR = 6.0f;

    enum State { Run, Over }
    State state = State.Run;

    // ---------------------------------------------------------------- entities
    class Pole
    {
        public Transform tr; public Material poleMat, flagMat;
        public float x, z, prevZ; public int side;   // side = +1 (right, pass to its LEFT) / -1 (left)
        public float wp;                              // ideal waypoint x for the weave line
        public bool resolved;
    }
    class Rock { public Transform tr; public float x, z, prevZ; public bool resolved; }
    class Stripe { public Transform tr; }
    class Tree { public Transform tr; public float baseZ; public float x; }

    readonly List<Pole>   poles   = new List<Pole>();
    readonly List<Rock>   rocks   = new List<Rock>();
    readonly List<Stripe> stripes = new List<Stripe>();
    readonly List<Tree>   trees   = new List<Tree>();

    // ---------------------------------------------------------------- scene refs
    Transform cam; Camera camComp;
    Transform rider, board, torso; Material boardMat, suitMat, coreMat;
    Light sun;
    TextMesh hudScore, hudBest, comboText, banner, dbg, hint;
    Transform boostFill, boostBack, feverTint;
    Material boostMat;

    // ---------------------------------------------------------------- run state
    float playerX, velX;
    float fwdSpeed, surge, runTime, distScore;
    int   score, best, comboC, carveCount, missCount, missStreak;
    const int MISS_LIMIT = 3;       // 3 blown gates in a row = you lose your line = wipeout
    float boost;                    // 0..1
    bool  fever; float feverTimer, feverFlash;
    int   poleParity; float spawnZ; // spawn cursor
    int   polesSpawned;
    float sprayCd, lastGap = 9f;

    // input
    bool ptrDown, ptrWasDown; float steerInput;
    bool attract = true;

    // camera / hud
    float camX, camXVel; float shakeT;
    float halfH = 5f, halfW = 8f, hudScale = 1f;
    const float HUD_Z = 7f, FOV = 60f;
    bool showDbg; float fps, bannerTimer, overTimer;

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("carverush_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildSlope();
        BuildRider();
        BuildHud();
        ResetRun(true);
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic, float smooth, float emi)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emi > 0f && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    // Full-bright unlit (Sprites/Default is always present in the WebGL build; URP/Unlit is stripped).
    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.98f, 0.92f);
        sun.intensity = 1.15f;
        sun.transform.rotation = Quaternion.Euler(46f, 28f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.62f, 0.74f, 0.92f);
        RenderSettings.ambientEquatorColor = new Color(0.70f, 0.78f, 0.88f);
        RenderSettings.ambientGroundColor  = new Color(0.55f, 0.62f, 0.72f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.80f, 0.88f, 0.98f);
        RenderSettings.fogStartDistance = 55f;
        RenderSettings.fogEndDistance = 165f;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.62f, 0.76f, 0.95f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 260f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 6.2f, -11f);
        cam.LookAt(new Vector3(0f, 0.6f, 20f));
    }

    // ===================================================================== slope
    void BuildSlope()
    {
        // big snow field
        var snow = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(snow); snow.name = "Snow";
        snow.transform.localScale = new Vector3(60f, 1f, 420f);
        snow.transform.localPosition = new Vector3(0f, -0.5f, 150f);
        snow.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.92f, 0.95f, 1f), 0.05f, 0.18f, 0f);

        // groomed piste band (slightly bluer, defines the run)
        var piste = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(piste); piste.name = "Piste";
        piste.transform.localScale = new Vector3(HALFX * 2f, 0.6f, 420f);
        piste.transform.localPosition = new Vector3(0f, -0.2f, 150f);
        piste.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.85f, 0.90f, 0.99f), 0.05f, 0.28f, 0f);

        // glowing edge rails
        for (int s = -1; s <= 1; s += 2)
        {
            var e = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(e); e.name = "Edge";
            e.transform.localScale = new Vector3(0.16f, 0.35f, 420f);
            e.transform.localPosition = new Vector3(HALFX * s, 0.05f, 150f);
            e.GetComponent<Renderer>().sharedMaterial = MatUnlit(new Color(0.35f, 0.6f, 1f));
        }

        // scrolling chevron distance stripes (speed sensation)
        for (int i = 0; i < 18; i++)
        {
            var g = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(g); g.name = "Stripe";
            g.transform.localScale = new Vector3(HALFX * 1.7f, 0.03f, 0.5f);
            g.GetComponent<Renderer>().sharedMaterial = MatUnlit(new Color(0.55f, 0.7f, 0.95f, 1f));
            stripes.Add(new Stripe { tr = g.transform });
        }

        // pine treeline flanking the piste (scenery + far silhouettes). Fixed pool, scroll + wrap.
        for (int i = 0; i < 34; i++)
        {
            bool left = (i % 2 == 0);
            float x = (left ? -1f : 1f) * (HALFX + Random.Range(1.6f, 9f));
            float bz = (i * 0.5f) * (220f / 17f) + Random.Range(-3f, 3f);   // spread both sides along span
            var t = BuildTree(x, bz);
            trees.Add(new Tree { tr = t, baseZ = bz, x = x });
        }
        BuildMountains();
        LayoutStripes(0f);
        LayoutTrees(0f);
    }

    // hazy snow-peak backdrop so the horizon isn't a flat wall of sky (static distant silhouettes)
    void BuildMountains()
    {
        var far = MatUnlit(new Color(0.90f, 0.93f, 1f));
        var mid = MatUnlit(new Color(0.78f, 0.85f, 0.97f));
        float[] xs = { -46f, -28f, -12f, 8f, 26f, 44f, 62f, -62f };
        for (int i = 0; i < xs.Length; i++)
        {
            var peak = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(peak); peak.name = "Peak";
            float s = Random.Range(20f, 34f);
            peak.transform.localScale = new Vector3(s, s, 3f);
            peak.transform.rotation = Quaternion.Euler(0f, 0f, 45f);
            float zz = Random.Range(120f, 150f);
            peak.transform.position = new Vector3(xs[i] + Random.Range(-5f, 5f), -s * 0.62f, zz);
            peak.GetComponent<Renderer>().sharedMaterial = (i % 2 == 0) ? far : mid;
        }
    }

    Transform BuildTree(float x, float z)
    {
        var root = new GameObject("Tree").transform;
        var trunk = GameObject.CreatePrimitive(PrimitiveType.Cylinder); NoCollide(trunk);
        trunk.transform.SetParent(root, false);
        trunk.transform.localScale = new Vector3(0.28f, 0.7f, 0.28f);
        trunk.transform.localPosition = new Vector3(0f, 0.7f, 0f);
        trunk.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.32f, 0.22f, 0.14f), 0.1f, 0.2f, 0f);

        var green = Mat(new Color(0.12f, 0.42f, 0.24f), 0.05f, 0.15f, 0f);
        var snowM = Mat(new Color(0.95f, 0.97f, 1f), 0.05f, 0.25f, 0f);
        float[] radii = { 1.45f, 0.98f, 0.52f };
        for (int k = 0; k < 3; k++)
        {
            var cone = GameObject.CreatePrimitive(PrimitiveType.Cylinder); NoCollide(cone);
            cone.transform.SetParent(root, false);
            float r = radii[k];
            cone.transform.localScale = new Vector3(r, 0.42f, r);
            cone.transform.localPosition = new Vector3(0f, 1.35f + k * 0.62f, 0f);
            cone.GetComponent<Renderer>().sharedMaterial = green;
        }
        // snowy tip
        var tip = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(tip);
        tip.transform.SetParent(root, false);
        tip.transform.localScale = new Vector3(0.5f, 0.5f, 0.5f);
        tip.transform.localPosition = new Vector3(0f, 3.15f, 0f);
        tip.GetComponent<Renderer>().sharedMaterial = snowM;
        root.localScale = Vector3.one * Random.Range(0.9f, 1.5f);
        return root;
    }

    void LayoutStripes(float scroll)
    {
        float span = 150f, step = span / stripes.Count;
        for (int i = 0; i < stripes.Count; i++)
        {
            float z = Mathf.Repeat(i * step - scroll, span) + 2f;
            stripes[i].tr.position = new Vector3(0f, 0.12f, z);
        }
    }

    void LayoutTrees(float scroll)
    {
        float span = 220f;
        foreach (var t in trees)
        {
            float z = Mathf.Repeat(t.baseZ - scroll, span) - 20f;
            t.tr.position = new Vector3(t.x, -0.3f, z);
        }
    }

    // ===================================================================== rider (snowboarder)
    void BuildRider()
    {
        rider = new GameObject("Rider").transform;
        board = new GameObject("Board").transform; board.SetParent(rider, false);
        torso = new GameObject("Torso").transform; torso.SetParent(rider, false);

        boardMat = Mat(new Color(0.98f, 0.35f, 0.12f), 0.3f, 0.6f, 0.12f);
        var deck = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(deck);
        deck.transform.SetParent(board, false);
        deck.transform.localScale = new Vector3(0.55f, 0.12f, 1.85f);
        deck.transform.localPosition = new Vector3(0f, 0.1f, 0f);
        deck.GetComponent<Renderer>().sharedMaterial = boardMat;
        // upturned nose + tail
        for (int s = -1; s <= 1; s += 2)
        {
            var tip = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(tip);
            tip.transform.SetParent(board, false);
            tip.transform.localScale = new Vector3(0.55f, 0.12f, 0.4f);
            tip.transform.localPosition = new Vector3(0f, 0.16f, 0.95f * s);
            tip.transform.localRotation = Quaternion.Euler(22f * s, 0f, 0f);
            tip.GetComponent<Renderer>().sharedMaterial = boardMat;
        }

        suitMat = Mat(new Color(0.15f, 0.55f, 0.95f), 0.2f, 0.4f, 0.08f);
        var legs = GameObject.CreatePrimitive(PrimitiveType.Capsule); NoCollide(legs);
        legs.transform.SetParent(torso, false);
        legs.transform.localScale = new Vector3(0.4f, 0.42f, 0.4f);
        legs.transform.localPosition = new Vector3(0f, 0.62f, 0f);
        legs.GetComponent<Renderer>().sharedMaterial = suitMat;

        var chest = GameObject.CreatePrimitive(PrimitiveType.Capsule); NoCollide(chest);
        chest.transform.SetParent(torso, false);
        chest.transform.localScale = new Vector3(0.5f, 0.4f, 0.5f);
        chest.transform.localPosition = new Vector3(0f, 1.15f, 0.02f);
        chest.transform.localRotation = Quaternion.Euler(18f, 0f, 0f);
        chest.GetComponent<Renderer>().sharedMaterial = suitMat;

        coreMat = MatUnlit(new Color(1f, 0.85f, 0.3f));
        var head = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(head);
        head.transform.SetParent(torso, false);
        head.transform.localScale = Vector3.one * 0.42f;
        head.transform.localPosition = new Vector3(0f, 1.62f, 0.06f);
        head.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.98f, 0.8f, 0.6f), 0.1f, 0.3f, 0f);

        // goggle band (glowing accent -> tints on FEVER)
        var goggles = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(goggles);
        goggles.transform.SetParent(torso, false);
        goggles.transform.localScale = new Vector3(0.44f, 0.16f, 0.12f);
        goggles.transform.localPosition = new Vector3(0f, 1.66f, 0.28f);
        goggles.GetComponent<Renderer>().sharedMaterial = coreMat;
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor; t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, out Material mat)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q); q.name = "Bar";
        mat = MatUnlit(c);
        q.GetComponent<Renderer>().sharedMaterial = mat;
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        Material bb;
        boostBack = MakeBar(new Color(0.16f, 0.24f, 0.4f, 0.85f), out bb);
        boostFill = MakeBar(new Color(0.3f, 0.8f, 1f, 1f), out boostMat);

        hudScore = MakeText(0.085f, new Color(0.1f, 0.2f, 0.4f), TextAnchor.UpperLeft, TextAlignment.Left);
        hudBest  = MakeText(0.060f, new Color(0.15f, 0.3f, 0.55f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText= MakeText(0.13f, new Color(0.05f, 0.35f, 0.7f), TextAnchor.MiddleCenter, TextAlignment.Center);
        banner   = MakeText(0.12f, new Color(0.1f, 0.2f, 0.4f), TextAnchor.MiddleCenter, TextAlignment.Center);
        hint     = MakeText(0.055f, new Color(0.12f, 0.28f, 0.5f), TextAnchor.MiddleCenter, TextAlignment.Center);
        dbg      = MakeText(0.040f, new Color(0.1f, 0.35f, 0.2f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        Material ft;
        feverTint = MakeBar(new Color(1f, 0.8f, 0.25f, 0f), out ft);
        feverTint.localPosition = new Vector3(0f, 0f, HUD_Z + 1.5f);
        feverTint.localScale = new Vector3(90f, 60f, 1f);

        comboText.text = ""; banner.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF = 7.4f;
        hudScale = Mathf.Clamp(halfW / REF, 0.42f, 1.2f);
        bool portrait = aspect < 0.95f;
        float ix = halfW * (portrait ? 0.97f : 0.93f), topY = halfH * 0.82f;

        hudScore.transform.localPosition = new Vector3(-ix, topY, HUD_Z); hudScore.characterSize = (portrait ? 0.052f : 0.082f) * hudScale;
        hudBest.transform.localPosition  = new Vector3( ix, topY, HUD_Z); hudBest.characterSize  = (portrait ? 0.044f : 0.056f) * hudScale;

        // BOOST/FEVER charge: thin full-width strip pinned above the text rows
        float barW = halfW * 1.94f, barH = halfH * 0.032f, barY = halfH * 0.955f;
        boostBack.localPosition = new Vector3(0f, barY, HUD_Z); boostBack.localScale = new Vector3(barW, barH, 1f);
        UpdateBoostBar(barW, barH, barY);

        dbg.transform.localPosition       = new Vector3(-ix, -halfH * 0.28f, HUD_Z); dbg.characterSize = 0.04f * hudScale;
        comboText.transform.localPosition = new Vector3(0f, -halfH * 0.44f, HUD_Z);
        float bannerY = (state == State.Over) ? halfH * 0.05f : halfH * 0.33f;
        banner.transform.localPosition    = new Vector3(0f, bannerY, HUD_Z); banner.characterSize = (portrait ? 0.09f : 0.115f) * hudScale;
        hint.transform.localPosition       = new Vector3(0f, -halfH * 0.66f, HUD_Z); hint.characterSize = (portrait ? 0.042f : 0.055f) * hudScale;
    }

    void UpdateBoostBar(float barW, float barH, float barY)
    {
        float f = Mathf.Clamp01(boost);
        boostFill.localScale = new Vector3(barW * f, barH * 0.72f, 1f);
        boostFill.localPosition = new Vector3(-barW * 0.5f + barW * f * 0.5f, barY, HUD_Z - 0.02f);
        boostMat.color = fever ? new Color(1f, 0.6f, 0.18f, 1f)
                               : Color.Lerp(new Color(0.35f, 0.8f, 1f, 1f), new Color(1f, 0.85f, 0.3f, 1f), f);
    }

    // ===================================================================== run reset
    void ResetRun(bool demo)
    {
        foreach (var p in poles) if (p.tr) Destroy(p.tr.gameObject); poles.Clear();
        foreach (var r in rocks) if (r.tr) Destroy(r.tr.gameObject); rocks.Clear();

        state = State.Run;
        runTime = 0f; distScore = 0f; score = 0; carveScore = 0; comboC = 0; carveCount = 0; missCount = 0; missStreak = 0;
        playerX = 0f; velX = 0f;
        fwdSpeed = SPD_BASE; surge = 0f; boost = 0f; fever = false; feverTimer = 0f; feverFlash = 0f;
        camX = 0f; camXVel = 0f; lastGap = 9f; sprayCd = 0f;
        attract = demo;
        overTimer = 0f; bannerTimer = 0f; steerInput = 0f;

        poleParity = 0; spawnZ = 34f; polesSpawned = 0;
        for (int k = 0; k < 6; k++) SpawnPole();

        SetAlpha(feverTint, 0f);
        comboText.text = ""; banner.text = "";
        bool portrait = camComp != null && camComp.aspect < 0.95f;
        hint.text = portrait ? "STEER to weave the gates\ncarve CLOSE to each pole"
                             : "STEER  L/R · A,D · drag  —  carve CLOSE inside each pole for POWDER";
        hudScore.gameObject.SetActive(true); hudBest.gameObject.SetActive(true);
        rider.position = new Vector3(0f, 0f, 0f);
        RefreshHud();
    }

    // ===================================================================== poles + rocks
    void SpawnPole()
    {
        int side = (poleParity % 2 == 0) ? 1 : -1;
        poleParity++;
        float gap = Mathf.Lerp(GAP_BASE, GAP_MIN, Mathf.Clamp01(runTime / 80f)) + Random.Range(-1.5f, 2f);
        float prevZ = spawnZ;
        spawnZ += gap;

        var root = new GameObject("Pole").transform;
        float px = side * POLE_X + Random.Range(-0.25f, 0.25f);

        var poleMat = Mat(side > 0 ? new Color(0.95f, 0.2f, 0.2f) : new Color(0.25f, 0.45f, 1f), 0.2f, 0.5f, 0.35f);
        var pole = GameObject.CreatePrimitive(PrimitiveType.Cylinder); NoCollide(pole);
        pole.transform.SetParent(root, false);
        pole.transform.localScale = new Vector3(0.22f, 1.5f, 0.22f);
        pole.transform.localPosition = new Vector3(0f, 1.5f, 0f);
        pole.GetComponent<Renderer>().sharedMaterial = poleMat;

        // triangular flag (points toward centre = the side to pass)
        var flagMat = MatUnlit(side > 0 ? new Color(1f, 0.35f, 0.35f) : new Color(0.45f, 0.65f, 1f));
        var flag = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(flag);
        flag.transform.SetParent(root, false);
        flag.transform.localScale = new Vector3(1.1f, 0.7f, 0.06f);
        flag.transform.localPosition = new Vector3(-side * 0.66f, 2.5f, 0f);
        flag.GetComponent<Renderer>().sharedMaterial = flagMat;

        // ground arrow chevron on the inside (glowing) — tells you which way to weave
        for (int c = 0; c < 2; c++)
        {
            var ar = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(ar);
            ar.transform.SetParent(root, false);
            ar.transform.localScale = new Vector3(1.0f, 0.04f, 0.18f);
            ar.transform.localPosition = new Vector3(-side * 0.75f, 0.14f, (c == 0 ? 0.32f : -0.32f));
            ar.transform.localRotation = Quaternion.Euler(0f, side * (c == 0 ? 38f : -38f), 0f);
            ar.GetComponent<Renderer>().sharedMaterial = flagMat;
        }

        root.position = new Vector3(px, 0f, spawnZ);
        var p = new Pole { tr = root, poleMat = poleMat, flagMat = flagMat, x = px, z = spawnZ, prevZ = spawnZ,
                           side = side, wp = px - side * IDEAL_GAP, resolved = false };
        poles.Add(p);
        polesSpawned++;

        // maybe drop a rock between the previous pole and this one (never in the opening gates)
        if (polesSpawned > 3 && poles.Count >= 2)
        {
            float rockChance = Mathf.Clamp01((runTime - 6f) / 40f) * 0.7f;
            if (Random.value < rockChance)
                SpawnRock(Mathf.Lerp(prevZ, spawnZ, Random.Range(0.4f, 0.6f)));
        }
    }

    void SpawnRock(float zr)
    {
        float lineX = IdealLineX(zr);
        // plant it ROCK_CLEAR off the ideal line, on whichever side keeps it on the piste
        float leftX = lineX - ROCK_CLEAR, rightX = lineX + ROCK_CLEAR;
        bool leftOk = leftX > -(PLAY_CLAMP - 0.3f), rightOk = rightX < (PLAY_CLAMP - 0.3f);
        float rx;
        if (leftOk && rightOk) rx = (Mathf.Abs(leftX) > Mathf.Abs(rightX)) ? rightX : leftX; // side w/ more room
        else if (leftOk) rx = leftX;
        else if (rightOk) rx = rightX;
        else return; // no safe placement -> skip

        var root = new GameObject("Rock").transform;
        var body = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(body);
        body.transform.SetParent(root, false);
        body.transform.localScale = new Vector3(1.5f, 1.0f, 1.4f);
        body.transform.localPosition = new Vector3(0f, 0.15f, 0f);
        body.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.34f, 0.36f, 0.42f), 0.1f, 0.3f, 0f);
        // snow cap
        var cap = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(cap);
        cap.transform.SetParent(root, false);
        cap.transform.localScale = new Vector3(1.35f, 0.55f, 1.25f);
        cap.transform.localPosition = new Vector3(0f, 0.55f, 0f);
        cap.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.95f, 0.97f, 1f), 0.05f, 0.25f, 0f);

        root.position = new Vector3(rx, 0f, zr);
        rocks.Add(new Rock { tr = root, x = rx, z = zr, prevZ = zr, resolved = false });
    }

    // ideal weave x at world-z, interpolating between bracketing pole waypoints (poles list is z-sorted)
    float IdealLineX(float z)
    {
        if (poles.Count == 0) return 0f;
        Pole lo = null, hi = null;
        foreach (var p in poles)
        {
            if (p.z <= z && (lo == null || p.z > lo.z)) lo = p;
            if (p.z >= z && (hi == null || p.z < hi.z)) hi = p;
        }
        if (lo == null) return hi.wp;
        if (hi == null) return lo.wp;
        if (Mathf.Approximately(lo.z, hi.z)) return lo.wp;
        float t = Mathf.Clamp01((z - lo.z) / (hi.z - lo.z));
        return Mathf.Lerp(lo.wp, hi.wp, t);
    }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);
        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadInput();

        if (state == State.Over) UpdateOver();
        else UpdatePlaying(dt);

        UpdateCamera(dt);
        UpdateFx(dt);
        ptrWasDown = ptrDown;
    }

    void ReadInput()
    {
        ptrDown = Input.GetMouseButton(0) || (Input.touchCount > 0 &&
                  Input.GetTouch(0).phase != TouchPhase.Ended && Input.GetTouch(0).phase != TouchPhase.Canceled);

        // any fresh manual input during attract just TAKES CONTROL (fresh gentle run)
        bool freshManual = (ptrDown && !ptrWasDown)
                         || Input.GetKeyDown(KeyCode.LeftArrow) || Input.GetKeyDown(KeyCode.RightArrow)
                         || Input.GetKeyDown(KeyCode.A) || Input.GetKeyDown(KeyCode.D)
                         || Input.GetKeyDown(KeyCode.Space);
        if (attract && freshManual && state == State.Run) { ResetRun(false); return; }

        float s = 0f;
        if (Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.A)) s -= 1f;
        if (Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.D)) s += 1f;
        if (ptrDown && camComp != null)
        {
            // proportional: pointer distance from screen centre -> steer amount
            float nx = (Input.mousePosition.x / Mathf.Max(1f, Screen.width)) - 0.5f;
            s = Mathf.Clamp(nx * 3.2f, -1f, 1f);
        }
        steerInput = s;
    }

    void UpdatePlaying(float dt)
    {
        runTime += dt;

        // forward motion + ramp
        float baseSpd = Mathf.Min(SPD_MAX, SPD_BASE + runTime * SPD_RAMP);
        surge = Mathf.MoveTowards(surge, 0f, dt * 6f);
        fwdSpeed = Mathf.Max(6f, baseSpd + surge + (fever ? 5f : 0f));
        float travel = fwdSpeed * dt;
        distScore += travel * (fever ? 2f : 1f);

        // steering
        float steer = attract ? AttractSteer() : steerInput;
        float targetVel = steer * MAX_LAT;
        velX = Mathf.MoveTowards(velX, targetVel, LAT_ACCEL * dt);
        playerX += velX * dt;
        if (playerX > PLAY_CLAMP)  { playerX = PLAY_CLAMP;  if (velX > 0f) velX = 0f; }
        if (playerX < -PLAY_CLAMP) { playerX = -PLAY_CLAMP; if (velX < 0f) velX = 0f; }
        rider.position = new Vector3(playerX, 0f, 0f);

        // powder spray while carving hard
        sprayCd -= dt;
        if (Mathf.Abs(velX) > 4.5f && sprayCd <= 0f)
        {
            sprayCd = 0.05f;
            Juice.Pop(new Vector3(playerX - Mathf.Sign(velX) * 0.4f, 0.1f, -0.4f),
                      new Color(0.92f, 0.96f, 1f), 3);
        }

        // move poles, resolve inside/outside pass by swept crossing of z=0
        for (int i = poles.Count - 1; i >= 0; i--)
        {
            var p = poles[i];
            p.prevZ = p.z; p.z -= travel; p.tr.position = new Vector3(p.x, 0f, p.z);
            if (!p.resolved && p.prevZ > 0f && p.z <= 0f) ResolvePole(p);
            if (p.z < -10f) { Destroy(p.tr.gameObject); poles.RemoveAt(i); }
        }
        while (poles.Count < 6) SpawnPole();

        // move rocks, resolve lethal overlap
        for (int i = rocks.Count - 1; i >= 0; i--)
        {
            var r = rocks[i];
            r.prevZ = r.z; r.z -= travel; r.tr.position = new Vector3(r.x, 0f, r.z);
            // lethal while the rock overlaps the rider's z-slab (dt-robust, not just the crossing frame)
            if (!r.resolved && r.z <= 1.4f && r.prevZ >= -1.4f)
            {
                if (Mathf.Abs(playerX - r.x) < ROCK_HIT + BOARD_HALF) { Wipeout(r.x, "WIPEOUT!"); return; }
                if (r.z <= -1.0f) r.resolved = true;   // safely past
            }
            if (r.z < -10f) { Destroy(r.tr.gameObject); rocks.RemoveAt(i); }
        }

        // scenery scroll
        LayoutStripes(distScore);
        LayoutTrees(distScore);

        score = Mathf.RoundToInt(distScore * 0.5f) + carveScore;
        if (score > best) { best = score; PlayerPrefs.SetInt("carverush_best", best); PlayerPrefs.Save(); }

        if (fever)
        {
            feverTimer -= dt;
            boost = Mathf.Clamp01(feverTimer / FEVER_DUR);
            if (feverTimer <= 0f) { fever = false; boost = 0f; banner.text = ""; }
        }

        if (runTime > 4.5f && state != State.Over) hint.text = "";
        RefreshHud();

        if (attract && runTime > 85f) ResetRun(true);
    }

    int carveScore;

    void ResolvePole(Pole p)
    {
        p.resolved = true;
        // signed inside clearance: >0 means correctly inside the pole
        float gap = (p.side > 0) ? (p.x - playerX) : (playerX - p.x);
        lastGap = gap;

        if (gap <= POLE_RAD) { MissGate(p); return; }

        float carveGap = gap - POLE_RAD;              // clearance from the flag
        if (carveGap <= CARVE_MAX)
        {
            missStreak = 0;                           // a real carve steadies your line
            comboC++; carveCount++;
            bool perfect = carveGap <= PERFECT_G;
            float close = Mathf.Clamp01(1f - carveGap / CARVE_MAX);   // 1 = razor
            int mult = fever ? 2 : 1;
            int gain = (perfect ? 45 : 18) + Mathf.RoundToInt(close * 42f);
            gain += Mathf.Min(comboC, 20) * 2;
            carveScore += gain * mult;

            if (!fever)
            {
                boost = Mathf.Clamp01(boost + (perfect ? 0.26f : 0.13f) + close * 0.06f);
                if (boost >= 1f) StartFever();
            }

            // rising pentatonic zip up the carve chain
            int[] pent = { 0, 2, 4, 7, 9, 12, 14, 16, 19, 21, 24 };
            float semis = pent[Mathf.Min(comboC - 1, pent.Length - 1)];
            Juice.Blip(523.25f * Mathf.Pow(2f, semis / 12f), 0.09f, 0.4f);
            Juice.Blip(perfect ? 1320f : 990f, 0.05f, 0.22f);

            // powder burst off the shaved pole
            Juice.Pop(new Vector3(p.x - p.side * 0.3f, 0.4f, 0.2f),
                      perfect ? new Color(1f, 0.95f, 0.7f) : new Color(0.9f, 0.96f, 1f), perfect ? 14 : 8);
            Juice.Shake(perfect ? 0.14f : 0.07f);
            surge = Mathf.Min(6f, surge + (perfect ? 2.2f : 1.1f));
            p.flagMat.color = new Color(1f, 1f, 0.85f);
            feverFlash = Mathf.Max(feverFlash, perfect ? 1f : 0.6f);

            if (perfect) { banner.text = "PERFECT CARVE!"; banner.color = new Color(0.9f, 0.55f, 0.1f); bannerTimer = 0.5f; }
        }
        else
        {
            // clean but wide -> survives, no reward, chain resets softly
            comboC = 0;
            Juice.Blip(330f, 0.05f, 0.2f);
        }
    }

    void MissGate(Pole p)
    {
        missCount++; missStreak++;
        comboC = 0;
        surge = Mathf.Min(surge, 0f) - 3.5f;     // brake tap
        p.flagMat.color = new Color(1f, 0.3f, 0.2f);
        if (fever && feverTimer > 1.2f) feverTimer = 1.2f;   // fever fades out on a miss

        if (missStreak >= MISS_LIMIT) { Wipeout(playerX, "LOST YOUR LINE!"); return; }
        Juice.Hit();
        banner.text = "MISSED GATE  " + missStreak + "/" + MISS_LIMIT;
        banner.color = new Color(0.85f, 0.25f, 0.2f); bannerTimer = 0.8f;
    }

    void StartFever()
    {
        fever = true; feverTimer = FEVER_DUR; boost = 1f;
        surge = Mathf.Min(8f, surge + 5f);
        banner.text = "FEVER  x2"; banner.color = new Color(1f, 0.55f, 0.1f); bannerTimer = 1.1f;
        Juice.Blip(660f, 0.14f, 0.4f); Juice.Blip(990f, 0.12f, 0.3f);
        Juice.Shake(0.22f);
        feverFlash = 1.2f;
    }

    void Wipeout(float rockX, string reason)
    {
        state = State.Over;
        fever = false; boost = 0f;
        if (score > best) { best = score; PlayerPrefs.SetInt("carverush_best", best); PlayerPrefs.Save(); }
        Juice.Lose(); Juice.Shake(0.6f);
        Juice.Pop(new Vector3(Mathf.Lerp(playerX, rockX, 0.5f), 0.4f, 0.1f), new Color(0.95f, 0.97f, 1f), 22);
        Juice.Pop(new Vector3(playerX, 0.4f, 0f), new Color(0.6f, 0.65f, 0.75f), 12);
        hint.text = "";
        hudScore.gameObject.SetActive(false); hudBest.gameObject.SetActive(false);
        bool portrait = camComp != null && camComp.aspect < 0.95f;
        string tail = portrait ? "\n\nTAP to ride again" : "\n\nTAP / R  to ride again";
        banner.text = reason + "\nSCORE  " + score + "\nBEST  " + best + tail;
        banner.color = new Color(0.1f, 0.2f, 0.4f);
        bannerTimer = 999f;
        overTimer = 2.6f;
    }

    void UpdateOver()
    {
        if (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Space) || (ptrDown && !ptrWasDown))
            ResetRun(false);
        else if (attract) { overTimer -= Time.deltaTime; if (overTimer <= 0f) ResetRun(true); }
    }

    // ---------------------------------------------------------------- idle demo autopilot
    // Follow the ideal weave line at a short lookahead: threads the poles on the inside and clears the
    // rocks (which are always planted off the line). Proves the run is always solvable.
    float AttractSteer()
    {
        float aim = IdealLineX(Mathf.Max(2.5f, fwdSpeed * 0.12f));
        return Mathf.Clamp((aim - playerX) * 1.3f, -1f, 1f);
    }

    // ---------------------------------------------------------------- camera
    float CamBack()
    {
        float aspect = Mathf.Max(0.35f, camComp != null ? camComp.aspect : 1.6f);
        return 11f + Mathf.Clamp((1.25f - aspect), 0f, 0.95f) * 6.5f;   // pull back when narrow
    }
    float CamHeight()
    {
        float aspect = Mathf.Max(0.35f, camComp != null ? camComp.aspect : 1.6f);
        return 6.0f + Mathf.Clamp((1.25f - aspect), 0f, 0.95f) * 2.2f;
    }

    void UpdateCamera(float dt)
    {
        if (camComp == null) return;
        AdjustHud();
        float targetFov = FOV + (fever ? 7f : 0f) + Mathf.Clamp((fwdSpeed - SPD_BASE) * 0.35f, 0f, 5f);
        camComp.fieldOfView = Mathf.Lerp(camComp.fieldOfView, targetFov, dt * 3f);

        camX = Mathf.Lerp(camX, playerX * 0.55f, 1f - Mathf.Exp(-dt * 6f));
        Vector3 want = new Vector3(camX, CamHeight(), -CamBack());
        cam.position = Vector3.SmoothDamp(cam.position, want, ref camXVel3, 0.12f);
        Quaternion look = Quaternion.LookRotation(new Vector3(playerX * 0.35f, 0.6f, 22f) - cam.position, Vector3.up);
        cam.rotation = look;
        if (shakeT > 0.001f)
        {
            shakeT = Mathf.Lerp(shakeT, 0f, dt * 9f);
            cam.rotation = look * Quaternion.Euler(Random.insideUnitSphere * shakeT * 2f);
        }
    }
    Vector3 camXVel3;

    // ---------------------------------------------------------------- fx + hud
    void UpdateFx(float dt)
    {
        if (feverFlash > 0f) feverFlash = Mathf.Max(0f, feverFlash - dt * 2.2f);

        // rider carves: roll into the turn, slight forward pitch
        if (board != null && torso != null)
        {
            float roll = Mathf.Clamp(-velX * 3.2f, -34f, 34f);
            float yaw = Mathf.Clamp(velX * 2.0f, -22f, 22f);
            Quaternion tgt = Quaternion.Euler(0f, yaw, roll);
            board.localRotation = Quaternion.Slerp(board.localRotation, tgt, 1f - Mathf.Exp(-dt * 12f));
            torso.localRotation = Quaternion.Slerp(torso.localRotation,
                Quaternion.Euler(6f, yaw * 0.6f, roll * 0.7f), 1f - Mathf.Exp(-dt * 12f));
        }

        // core/goggle tint on fever
        if (coreMat != null)
            coreMat.color = fever ? new Color(1f, 0.6f, 0.15f) : new Color(1f, 0.85f, 0.3f);

        // fever golden bloom (subtle so the bright snow stays readable)
        float targetA = (fever && state != State.Over) ? 0.09f + Mathf.Sin(Time.time * 9f) * 0.02f : 0f;
        var ftr = feverTint.GetComponent<Renderer>();
        SetAlpha(feverTint, Mathf.MoveTowards(ftr.sharedMaterial.color.a, targetA, dt * 1.2f));

        // combo readout
        if (comboC >= 2 && state != State.Over)
        {
            bool portrait = camComp != null && camComp.aspect < 0.95f;
            comboText.text = (fever ? "FEVER x2  ·  " : "") + "CARVE CHAIN x" + comboC;
            comboText.color = fever ? new Color(1f, 0.55f, 0.1f) : new Color(0.05f, 0.4f, 0.75f);
            comboText.characterSize = ((portrait ? 0.05f : 0.078f) + feverFlash * 0.028f) * hudScale;
        }
        else comboText.text = "";

        if (bannerTimer > 0f && state != State.Over)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) banner.text = "";
        }

        if (showDbg)
            dbg.text = string.Format(
                "fps {0:00}  state {1}  attract {2}\nspd {3:0.0} (surge {4:0.0})  x {5:0.00}  vx {6:0.0}\nsteer {7:0.00}  lastGap {8:0.00}  boost {9:0.00}  FEVER {10}\ncombo {11}  carves {12}  miss {13}  poles {14}  rocks {15}\nscore {16}",
                fps, state, attract, fwdSpeed, surge, playerX, velX,
                (attract ? AttractSteer() : steerInput), lastGap, boost, fever,
                comboC, carveCount, missCount, poles.Count, rocks.Count, score);
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score + "\nSPD  " + Mathf.RoundToInt(fwdSpeed * 3.6f) + " km/h";
        if (hudBest) hudBest.text = "BEST\n" + best;
    }

    void SetAlpha(Transform t, float a)
    {
        var r = t.GetComponent<Renderer>();
        if (r == null) return;
        var c = r.sharedMaterial.color; c.a = a; r.sharedMaterial.color = c;
    }
}
