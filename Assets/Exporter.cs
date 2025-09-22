using UnityEngine;
using System.IO;
using System.Collections.Generic;

public class RinkCocoExporter : MonoBehaviour
{
    [Header("Scene")]
    public Camera renderCamera;
    public Transform rinkRoot;              // center at (0,0,0) is perfect
    public Transform keypointsParent;       // children named "00","01",...

    [Header("Capture")]
    [Tooltip("Number of frames to capture for EACH camera position")]
    public int framesToCapture = 100;
    public string outputDir = "DatasetOut";
    public int overrideWidth = 1920;
    public int overrideHeight = 1080;
    public bool planeIsXZ = true;           // rink plane on XZ

    [Header("Visibility / Occlusion")]
    public bool checkOcclusion = false;
    public LayerMask occlusionMask = ~0;

    [Header("COCO metadata")]
    public string categoryName = "rink";
    public int categoryId = 1;

    [Header("Randomization")]
    public LightingRandomizer lightingRandomizer;
    public int seed = 1234;                 // reproducible runs

    // ──────────────────────────────────────────────────────────────
    // CAMERA MODES
    // ─────────────────────────────────────────────────────────────
    [Header("Broadcast sweep (PAN like TV)")]
    public bool broadcastSweep = true;

    [Tooltip("Start position of the sweep (usually one goal net)")]
    public Transform startNet;

    [Tooltip("End position of the sweep (usually opposite goal net)")]
    public Transform endNet;

    [Tooltip("Array of camera positions to sweep from. Each position will do a complete sweep.")]
    public Transform[] broadcastPositions;

    [Header("Broadcast sweep – look & feel")]
    public float fovStart = 38f;
    public float fovEnd = 44f;
    public float rollDriftDeg = 1.0f;         // slow drift over sweep
    public float jitterAmplitudeDeg = 0.15f;  // tiny operator hand jitter (angular)
    public float jitterFreq = 3.5f;           // Hz-ish
    public float targetJitterMeters = 0.35f;  // XY jitter on look-at point
    public bool easeInOut = true;

    int W, H, frameIdx = 0, nextAnnId = 1, nextImgId = 1;

    [System.Serializable] class ImageRec { public int id; public string file_name; public int width, height; }
    [System.Serializable]
    class AnnRec
    {
        public int id, image_id, category_id, iscrowd, num_keypoints;
        public List<float> keypoints = new List<float>(); // [x,y,v]...
        public List<float> bbox = new List<float>();      // [x,y,w,h]
        public float area;
        public List<float> planeXY = new List<float>();   // [X,Y]...
    }
    [System.Serializable] class CatRec { public int id; public string name = "rink"; public string supercategory = "object"; }
    [System.Serializable] class FrameDoc { public List<ImageRec> images; public List<AnnRec> annotations; public List<CatRec> categories; }

    // Cached for sweep:
    Vector3 _broadcastCamPos;
    Vector3 _rinkCenter;
    float _timeZero;

    void Start()
    {
        if (!Directory.Exists(outputDir)) Directory.CreateDirectory(outputDir);
        W = (overrideWidth > 0) ? overrideWidth : renderCamera.pixelWidth;
        H = (overrideHeight > 0) ? overrideHeight : renderCamera.pixelHeight;
        renderCamera.nearClipPlane = 0.05f;

        // High-res anti-aliasing for clean edges
        renderCamera.allowMSAA = true;
        QualitySettings.antiAliasing = 8;

        // Make randomness reproducible
        Random.InitState(seed);

        // Rink center
        _rinkCenter = (rinkRoot != null) ? rinkRoot.position : Vector3.zero;

        // Initialize broadcast camera position
        if (broadcastSweep)
        {
            if (broadcastPositions == null || broadcastPositions.Length == 0)
            {
                Debug.LogError("No broadcast positions assigned! Please add at least one camera position transform.");
                return;
            }

            _broadcastCamPos = broadcastPositions[0].position;
            renderCamera.transform.position = _broadcastCamPos;
            renderCamera.fieldOfView = fovStart;
            _timeZero = Time.time;
        }

        StartCoroutine(CaptureLoop());
    }

    System.Collections.IEnumerator CaptureLoop()
    {
        var kps = new List<Transform>();
        foreach (Transform t in keypointsParent.GetComponentsInChildren<Transform>(true))
            if (t != keypointsParent) kps.Add(t);
        kps.Sort((a, b) => string.CompareOrdinal(a.name, b.name));

        int totalPositions = (broadcastPositions != null) ? broadcastPositions.Length : 1;

        for (int posIdx = 0; posIdx < totalPositions; posIdx++)
        {
            // Update camera position for this sweep
            if (broadcastPositions != null)
            {
                _broadcastCamPos = broadcastPositions[posIdx].position;
            }

            // Start a fresh "look" (lighting/intrinsics/post-fx) for this sweep; reproducible via seed+posIdx
            if (lightingRandomizer != null)
            {
                lightingRandomizer.StartSequence(seed + posIdx);
            }

            // Randomize sweep feel (FOV ramp, jitters, micro-offset)
            RandomizeSweepParameters();

            for (int i = 0; i < framesToCapture; i++)
            {
                if (broadcastSweep)
                {
                    // t in [0,1] for current sweep
                    float t = (framesToCapture <= 1) ? 1f : (float)i / (framesToCapture - 1);

                    // Ping-pong with ease-in/out: startNet -> endNet, then back
                    float pingPong;
                    if (t <= 0.5f)
                    {
                        float t1 = t * 2f;
                        pingPong = EaseInOutCubic(t1);
                    }
                    else
                    {
                        float t2 = (t - 0.5f) * 2f;
                        pingPong = 1f - EaseInOutCubic(t2);
                    }

                    // Interpolate look target (XZ plane)
                    Vector3 from = (startNet != null) ? startNet.position : (_rinkCenter + new Vector3(+25f, 0f, 0f));
                    Vector3 to = (endNet != null) ? endNet.position : (_rinkCenter + new Vector3(-25f, 0f, 0f));
                    Vector3 target = Vector3.Lerp(from, to, pingPong);

                    // Deterministic small look-target jitter (operator corrections)
                    float tm = i / Mathf.Max(1f, (framesToCapture - 1f));
                    float jitterX = (Mathf.PerlinNoise(2.13f, tm * jitterFreq) - 0.5f) * 2f * targetJitterMeters;
                    float jitterZ = (Mathf.PerlinNoise(7.01f, tm * (jitterFreq * 0.8f)) - 0.5f) * 2f * targetJitterMeters;
                    target += new Vector3(jitterX, 0f, jitterZ);

                    // Fixed gantry position, look at target
                    renderCamera.transform.position = _broadcastCamPos;
                    renderCamera.transform.rotation = Quaternion.LookRotation((target - _broadcastCamPos).normalized, Vector3.up);

                    // Subtle roll drift across the sweep
                    float roll = Mathf.Lerp(-rollDriftDeg, rollDriftDeg, t);

                    // Tiny handheld angular jitter (deterministic)
                    float jYaw = (Mathf.PerlinNoise(11.11f, tm * jitterFreq) - 0.5f) * 2f * jitterAmplitudeDeg;
                    float jPitch = (Mathf.PerlinNoise(23.23f, tm * (jitterFreq * 1.3f)) - 0.5f) * 2f * jitterAmplitudeDeg;

                    renderCamera.transform.rotation =
                        Quaternion.AngleAxis(roll, renderCamera.transform.forward) *
                        Quaternion.AngleAxis(jYaw, Vector3.up) *
                        Quaternion.AngleAxis(jPitch, renderCamera.transform.right) *
                        renderCamera.transform.rotation;

                    // Optional zoom ramp
                    renderCamera.fieldOfView = Mathf.Lerp(fovStart, fovEnd, t);
                }

                // Per-frame small lighting/post-fx drift
                if (lightingRandomizer != null)
                {
                    lightingRandomizer.DriftPerFrame();
                }

                yield return new WaitForEndOfFrame();

                string stem = $"frame_{(frameIdx + 1):0000}";
                string imagePath = Path.Combine(outputDir, stem + ".jpg");
                string jsonPath = Path.Combine(outputDir, stem + ".json");

                SaveCameraJPG(renderCamera, imagePath, W, H);
                SaveCameraJPGWithKeypoints(renderCamera, imagePath.Replace(".jpg", "_marked.jpg"), W, H, kps);

                var img = new ImageRec { id = nextImgId++, file_name = Path.GetFileName(imagePath), width = W, height = H };
                var ann = new AnnRec { id = nextAnnId++, image_id = img.id, category_id = categoryId, iscrowd = 0 };

                float xMin = float.PositiveInfinity, yMin = float.PositiveInfinity;
                float xMax = float.NegativeInfinity, yMax = float.NegativeInfinity;
                int visibleCount = 0;

                foreach (var kp in kps)
                {
                    Vector3 vp = renderCamera.WorldToViewportPoint(kp.position);
                    bool inFront = vp.z > 0f;
                    bool inFrame = vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f;

                    int v = 0; float x = 0f, y = 0f;

                    if (inFront && inFrame)
                    {
                        float px = vp.x * W;
                        float pyUnity = vp.y * H;
                        float py = H - pyUnity;  // flip for COCO

                        bool occluded = false;
                        if (checkOcclusion)
                        {
                            Vector3 dir = (kp.position - renderCamera.transform.position);
                            float dist = dir.magnitude;
                            if (Physics.Raycast(renderCamera.transform.position, dir.normalized,
                                                out RaycastHit hit, dist - 0.001f, occlusionMask))
                                occluded = (hit.transform != kp);
                        }

                        v = occluded ? 1 : 2;
                        x = px; y = py;

                        xMin = Mathf.Min(xMin, x);
                        yMin = Mathf.Min(yMin, y);
                        xMax = Mathf.Max(xMax, x);
                        yMax = Mathf.Max(yMax, y);

                        if (v > 0) visibleCount++;
                    }

                    ann.keypoints.Add(x); ann.keypoints.Add(y); ann.keypoints.Add(v);

                    if (rinkRoot != null)
                    {
                        Vector3 local = rinkRoot.InverseTransformPoint(kp.position);
                        float X = local.x;
                        float Y = planeIsXZ ? local.z : local.y;
                        ann.planeXY.Add(X); ann.planeXY.Add(Y);
                    }
                }

                if (visibleCount > 0)
                {
                    float w = Mathf.Max(0f, xMax - xMin);
                    float h = Mathf.Max(0f, yMax - yMin);
                    float bx = Mathf.Clamp(xMin, 0, W - 1);
                    float by = Mathf.Clamp(yMin, 0, H - 1);
                    float bw = Mathf.Clamp(bx + w, 0, W) - bx;
                    float bh = Mathf.Clamp(by + h, 0, H) - by;
                    ann.bbox.Add(bx); ann.bbox.Add(by); ann.bbox.Add(bw); ann.bbox.Add(bh);
                    ann.area = bw * bh;
                }
                else
                {
                    ann.bbox.Add(0); ann.bbox.Add(0); ann.bbox.Add(0); ann.bbox.Add(0);
                    ann.area = 0;
                }
                ann.num_keypoints = visibleCount;

                var doc = new FrameDoc
                {
                    images = new List<ImageRec> { img },
                    annotations = new List<AnnRec> { ann },
                    categories = new List<CatRec> { new CatRec { id = categoryId, name = categoryName } }
                };

                File.WriteAllText(jsonPath, JsonUtility.ToJson(doc, true));
                frameIdx++;

                if (((posIdx * framesToCapture) + i) % 10 == 0)
                    Debug.Log($"Captured {frameIdx}/{framesToCapture} → {Path.GetFullPath(outputDir)}");
            }
        }

        Debug.Log($"Done. Wrote {frameIdx} frames to {Path.GetFullPath(outputDir)}");
    }

    // Easing for natural operator pan
    static float EaseInOutCubic(float t)
    {
        return (t < 0.5f) ? 4f * t * t * t : 1f - Mathf.Pow(-2f * t + 2f, 3f) / 2f;
    }

    // Minimal per-sweep parameter randomization (reproducible via global seed)
    void RandomizeSweepParameters()
    {
        // Sample reasonable NHL-ish ranges. You can replace with profile values later.
        fovStart = Random.Range(34f, 42f);
        fovEnd = Random.Range(40f, 48f);
        rollDriftDeg = Random.Range(0.5f, 1.0f);
        jitterAmplitudeDeg = Random.Range(0.10f, 0.20f);
        targetJitterMeters = Random.Range(0.20f, 0.50f);
        jitterFreq = Random.Range(2.5f, 4.5f);

        // tiny camera micro-offset (centimeters) to avoid pixel-identical frames
        var micro = new Vector3(Random.Range(-0.15f, 0.15f),
                                Random.Range(-0.10f, 0.10f),
                                Random.Range(-0.15f, 0.15f));
        // Only offset if broadcast cam pos is already set
        if (broadcastSweep)
            renderCamera.transform.position = _broadcastCamPos + micro;
    }

    static void SaveCameraJPG(Camera cam, string path, int w, int h)
    {
        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
        var prevTarget = cam.targetTexture;
        var prevActive = RenderTexture.active;
        cam.targetTexture = rt;
        cam.Render();
        RenderTexture.active = rt;

        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tex.Apply();
        File.WriteAllBytes(path, tex.EncodeToJPG());

        cam.targetTexture = prevTarget;
        RenderTexture.active = prevActive;
        Object.Destroy(rt); Object.Destroy(tex);
    }

    static void SaveCameraJPGWithKeypoints(Camera cam, string path, int w, int h, List<Transform> kps)
    {
        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
        var prevTarget = cam.targetTexture;
        var prevActive = RenderTexture.active;
        cam.targetTexture = rt;
        cam.Render();
        RenderTexture.active = rt;

        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tex.Apply();

        for (int i = 0; i < kps.Count; i++)
        {
            var kp = kps[i];
            Vector3 vp = cam.WorldToViewportPoint(kp.position);
            if (vp.z > 0f && vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f)
            {
                int px = Mathf.RoundToInt(vp.x * w);
                int py = Mathf.RoundToInt(vp.y * h);
                float t = (float)i / Mathf.Max(1, kps.Count - 1);
                Color dotColor = Color.Lerp(Color.white, Color.red, t);
                DrawDot(tex, px, py, 6, dotColor);
            }
        }

        tex.Apply();
        File.WriteAllBytes(path, tex.EncodeToJPG());

        cam.targetTexture = prevTarget;
        RenderTexture.active = prevActive;
        Object.Destroy(rt); Object.Destroy(tex);
    }

    static void DrawDot(Texture2D tex, int cx, int cy, int radius, Color color)
    {
        int w = tex.width, h = tex.height;
        for (int dx = -radius; dx <= radius; dx++)
            for (int dy = -radius; dy <= radius; dy++)
            {
                if (dx * dx + dy * dy <= radius * radius)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x >= 0 && x < w && y >= 0 && y < h)
                        tex.SetPixel(x, y, color);
                }
            }
    }
}
