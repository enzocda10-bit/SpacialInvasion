using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// Cutscene de introdução do Spacial Invasion.
///
/// Roda numa cópia da cena Game (mesmo ambiente, mesmos inimigos, mesmo boss). No Awake ele
/// desliga toda a parte de gameplay (Player, IA, portas, HUD, Cinemachine) e assume a câmera.
///
/// Os planos de câmera NÃO são posições fixas: cada plano é montado a partir da posição real
/// de cada inimigo/boss e validado antes de ser usado:
///  - a câmera precisa estar dentro da área navegável do mesmo andar (NavMesh),
///  - não pode encostar em nenhum collider nem em nenhuma malha sem collider (tetos, luzes, dutos),
///  - não pode ficar abaixo/acima dos limites de altura do andar,
///  - precisa ter linha de visão limpa até o personagem durante TODO o movimento.
/// Se o plano ideal não passar, ele testa outros ângulos e distâncias menores; se nada passar,
/// o plano é pulado. Assim a câmera nunca atravessa parede, teto ou personagem.
///
/// Qualquer tecla [Espaço], [Enter], [Esc] ou clique pula a cutscene.
/// </summary>
[DefaultExecutionOrder(-10000)]
public class IntroCutscene : MonoBehaviour
{
    [Header("Fluxo")]
    [Tooltip("LIGADO: ao terminar, carrega a cena 'Next Scene' (use numa cena só de cutscene, antes do jogo).\n" +
             "DESLIGADO: ao terminar, continua NESTA cena e devolve o controle ao jogador (use dentro da cena Game).")]
    [SerializeField] private bool loadNextSceneOnEnd = true;
    [Tooltip("Cena carregada quando a cutscene termina (só usada com 'Load Next Scene On End' ligado).")]
    [SerializeField] private string nextScene = "Game";
    [SerializeField] private bool allowSkip = true;
    [Tooltip("Mostra a cutscene só na primeira vez por sessão (ao morrer e tentar de novo, vai direto pro jogo).")]
    [SerializeField] private bool playOnlyOnce = true;

    [Header("Áudio")]
    [SerializeField] private AudioClip music;
    [SerializeField, Range(0f, 1f)] private float musicVolume = 0.6f;
    [Tooltip("Som alienígena usado (com pitch grave) como rugido dos inimigos e do boss.")]
    [SerializeField] private AudioClip alienSound;
    [SerializeField, Range(0f, 1f)] private float sfxVolume = 0.9f;
    [Tooltip("Volume da sirene de alerta. 0 = sem sirene.")]
    [SerializeField, Range(0f, 1f)] private float sirenVolume = 0.08f;
    [Tooltip("Opcional: arraste aqui outro áudio de sirene/alarme. Vazio = sirene gerada por código.")]
    [SerializeField] private AudioClip sirenOverride;

    [Header("Textos")]
    [SerializeField] private string alertTitle = "ALERTA VERMELHO";
    [SerializeField] private string alertSubtitle = "INVASÃO DETECTADA A BORDO";
    [SerializeField] private string lineArrival = "Sem aviso, uma força alienígena invadiu a nave.";
    [SerializeField] private string lineSectors = "Em poucos minutos, eles tomaram todos os setores.";
    [SerializeField] private string lineEverywhere = "Agora estão por toda parte...";
    [SerializeField] private string lineHunt = "...caçando qualquer sobrevivente.";
    [SerializeField] private string lineBoss = "No coração da nave, o líder deles aguarda.";
    [SerializeField] private string bossTitle = "COMANDANTE ALIENÍGENA";
    [SerializeField] private string bossSubtitle = "LÍDER DA INVASÃO";
    [SerializeField] private string missionTitle = "SUA MISSÃO";
    [SerializeField] private string[] missionLines =
    {
        "Elimine os alienígenas que invadiram a nave",
        "Derrote o Comandante Alienígena",
    };
    [SerializeField] private string missionFooter = "Retome a nave. Boa sorte, soldado.";
    [SerializeField] private string skipText = "[ESPAÇO]  PULAR";

    [Header("Câmera (anti-clipping)")]
    [Tooltip("Raio da 'bolha' da câmera: nenhuma geometria pode entrar nela.")]
    [SerializeField] private float cameraRadius = 0.3f;
    [Tooltip("Altura mínima da câmera em relação ao chão do andar.")]
    [SerializeField] private float minCameraHeight = 0.45f;
    [Tooltip("Mostra no Console quais planos foram montados ou pulados.")]
    [SerializeField] private bool debugLog = false;

    // ───────────────────────────────────────────────────────────── tipos internos

    private class Actor
    {
        public Transform root;
        public Animator animator;
        public NavMeshAgent agent;
        public Renderer[] renderers;
        public float floorY;
        public float height = 2f;
        public float radius = 0.5f;
        public float maxCamHeight = 3f;
        public Bounds bounds;
        public float openYaw;
        public float openScore;
        public Vector3 startPosition;
        public Quaternion startRotation;
        public Rigidbody body;
        public bool bodyWasKinematic;

        public Vector3 Ground => new Vector3(root.position.x, floorY, root.position.z);
        public Vector3 Chest => root.position + Vector3.up * (height * 0.62f);
        public Vector3 Head => root.position + Vector3.up * (height * 0.86f);
    }

    /// <summary>Caixa orientada de uma malha sem collider (teto, luz, duto...).</summary>
    private struct Box
    {
        public Matrix4x4 worldToLocal;
        public Bounds local;
        public Vector3 invScale;
        public Bounds world;

        public bool Contains(Vector3 p, float radius)
        {
            Vector3 lp = worldToLocal.MultiplyPoint3x4(p) - local.center;
            Vector3 e = local.extents;
            return Mathf.Abs(lp.x) <= e.x + radius * invScale.x
                && Mathf.Abs(lp.y) <= e.y + radius * invScale.y
                && Mathf.Abs(lp.z) <= e.z + radius * invScale.z;
        }

        public bool Segment(Vector3 a, Vector3 b, out float tEnter)
        {
            Vector3 la = worldToLocal.MultiplyPoint3x4(a);
            Vector3 d = worldToLocal.MultiplyPoint3x4(b) - la;
            Vector3 mn = local.min, mx = local.max;
            float t0 = 0f, t1 = 1f;
            tEnter = 0f;
            for (int k = 0; k < 3; k++)
            {
                if (Mathf.Abs(d[k]) < 1e-6f)
                {
                    if (la[k] < mn[k] || la[k] > mx[k]) return false;
                    continue;
                }
                float inv = 1f / d[k];
                float ta = (mn[k] - la[k]) * inv;
                float tb = (mx[k] - la[k]) * inv;
                if (ta > tb) { float tmp = ta; ta = tb; tb = tmp; }
                if (ta > t0) t0 = ta;
                if (tb < t1) t1 = tb;
                if (t0 > t1) return false;
            }
            tEnter = t0;
            return true;
        }
    }

    /// <summary>Movimento de câmera em coordenadas polares em volta de um pivô.</summary>
    private class Shot
    {
        public Vector3 pivot;
        public float floorY;
        public float yawA, yawB, distA, distB, hA, hB;
        public float fovA = 45f, fovB = 45f;
        public float duration = 4f;
        public float handheld = 0.3f;
        public Func<float, Vector3> look;

        public Vector3 Eval(float t)
        {
            float e = Ease(t);
            float yaw = Mathf.Lerp(yawA, yawB, e);
            float d = Mathf.Lerp(distA, distB, e);
            float h = Mathf.Lerp(hA, hB, e);
            Vector3 dir = Quaternion.Euler(0f, yaw, 0f) * Vector3.forward;
            return new Vector3(pivot.x + dir.x * d, floorY + h, pivot.z + dir.z * d);
        }

        public float MidYaw => (yawA + yawB) * 0.5f;
    }

    private struct ShotSpec
    {
        public float distA, distB, hA, hB, span, fovA, fovB, duration, handheld, minDist;
    }

    private class ActorShot
    {
        public Shot shot;
        public Actor a, b;
        public bool canRun;
        public Vector3 runTarget;
    }

    // ───────────────────────────────────────────────────────────── estado

    private Camera cam;
    private Quaternion camRot;
    private float focusDistance = 5f;

    private VolumeProfile profile;
    private Vignette vignette;
    private ColorAdjustments colorAdjust;
    private ChromaticAberration chroma;
    private DepthOfField dof;

    private AudioSource musicSource, sirenSource;
    private AudioClip sirenClip, boomClip, droneClip;

    private RectTransform barTop, barBottom;
    private Image fade, flash;
    private TextMeshProUGUI subtitle, alertText, alertSub, titleSmall, titleBig, skipHint;
    private CanvasGroup missionGroup;
    private TextMeshProUGUI missionHeader, missionFooterText;
    private readonly List<TextMeshProUGUI> missionItems = new List<TextMeshProUGUI>();
    private Coroutine subtitleRoutine;

    private readonly List<Actor> enemies = new List<Actor>();
    private Actor boss;
    private readonly List<Actor> allActors = new List<Actor>();
    private readonly HashSet<Collider> actorColliders = new HashSet<Collider>();
    private readonly List<Box> allBoxes = new List<Box>();
    private readonly List<Box> boxes = new List<Box>();
    private readonly RaycastHit[] hitBuffer = new RaycastHit[64];
    private readonly Collider[] overlapBuffer = new Collider[32];
    private bool navAvailable;

    private bool hasIntroEye;
    private Vector3 introEye;
    private float introYaw;

    private Shot introShot;
    private ActorShot enemyPushIn, enemyGroup, enemyCharge;
    private Shot bossReveal, bossCloseUp, bossLeap, bossMission;
    private float bossJumpHeight;

    private float shake;
    private float chromaKick;
    private float alertBlend;
    private Color gradeFilter = Color.white;
    private float gradeExposure;
    private float gradeSaturation;
    private float dofAperture = 5.6f;
    private bool ending;
    private float startTime;

    // O que foi desligado, para devolver exatamente igual quando a cutscene roda dentro do jogo.
    private readonly List<GameObject> deactivatedObjects = new List<GameObject>();
    private readonly List<Behaviour> disabledBehaviours = new List<Behaviour>();
    private GameObject cameraObject, volumeObject, uiObject;
    private static bool playedThisSession;

    /// <summary>Sem nome de cena, não há para onde ir: fica na cena atual.</summary>
    private bool LoadsNextScene => loadNextSceneOnEnd && !string.IsNullOrWhiteSpace(nextScene);

    private const float BarHeight = 118f;
    private static readonly Color Accent = new Color(1f, 0.36f, 0.26f);

    // ───────────────────────────────────────────────────────────── ciclo de vida

    private void Awake()
    {
        if (playOnlyOnce && playedThisSession)
        {
            // Já foi vista: não mexe em nada no jogo. Numa cena só de cutscene, segue direto.
            enabled = false;
            if (LoadsNextScene) SceneManager.LoadScene(nextScene);
            Destroy(gameObject);
            return;
        }
        playedThisSession = true;

        Time.timeScale = 1f;
        startTime = Time.time;
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;

        CaptureIntroEye();
        CollectActors();
        DisableGameplay();
        SetupCamera();
        SetupPostProcessing();
        SetupAudio();
        BuildUI();
    }

    private void Start()
    {
        StartCoroutine(Sequence());
    }

    private void Update()
    {
        if (allowSkip && !ending && Time.time - startTime > 0.6f &&
            (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Return) ||
             Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(0)))
        {
            Skip();
        }

        shake = Mathf.Max(0f, shake - Time.deltaTime * 1.5f);
        chromaKick = Mathf.Max(0f, chromaKick - Time.deltaTime * 1.2f);
        UpdatePostProcessing();
    }

    // ───────────────────────────────────────────────────────────── preparação da cena

    private void CaptureIntroEye()
    {
        Camera main = Camera.main;
        if (main != null)
        {
            introEye = main.transform.position;
            Vector3 f = main.transform.forward;
            introYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            hasIntroEye = true;
            return;
        }

        GameObject player = GameObject.FindGameObjectWithTag("Player");
        if (player != null)
        {
            introEye = player.transform.position + Vector3.up * 0.5f;
            introYaw = player.transform.eulerAngles.y;
            hasIntroEye = true;
        }
    }

    private void CollectActors()
    {
        foreach (Enemy e in FindObjectsOfType<Enemy>())
        {
            Actor a = MakeActor(e.transform);
            enemies.Add(a);
            allActors.Add(a);
        }

        Boss b = FindObjectOfType<Boss>();
        if (b != null)
        {
            boss = MakeActor(b.transform);
            allActors.Add(boss);
            if (b.TryGetComponent(out Rigidbody rb))
            {
                boss.body = rb;
                boss.bodyWasKinematic = rb.isKinematic;
                rb.isKinematic = true;
            }
        }
    }

    private Actor MakeActor(Transform root)
    {
        var a = new Actor
        {
            root = root,
            animator = root.GetComponentInChildren<Animator>(),
            agent = root.GetComponent<NavMeshAgent>(),
            floorY = root.position.y,
            startPosition = root.position,
            startRotation = root.rotation,
        };

        var list = new List<Renderer>();
        foreach (Renderer r in root.GetComponentsInChildren<Renderer>())
        {
            if (r is SkinnedMeshRenderer || r is MeshRenderer) list.Add(r);
        }
        a.renderers = list.ToArray();

        foreach (Collider c in root.GetComponentsInChildren<Collider>(true)) actorColliders.Add(c);
        return a;
    }

    private void DisableGameplay()
    {
        GameObject player = GameObject.FindGameObjectWithTag("Player");
        Deactivate(player);

        DisableAll<Player>();
        DisableAll<Gun>();
        DisableAll<Enemy>();
        DisableAll<EnemyFollow>();
        DisableAll<Boss>();
        DisableAll<EnemyCounter>();
        DisableAll<HorizontalDoorSensor>();
        DisableAll<VerticalDoorSensor>();
        DisableAll<MusicManager>();
        DisableAll<LookForCamera>();

        // HUD e barras de vida flutuantes dos inimigos.
        foreach (Canvas c in FindObjectsOfType<Canvas>(true))
        {
            if (c.isRootCanvas) Deactivate(c.gameObject);
        }

        // Cinemachine (Brain + Virtual Camera) sem depender do pacote em tempo de compilação.
        foreach (Behaviour b in FindObjectsOfType<Behaviour>(true))
        {
            string ns = b.GetType().Namespace;
            if (ns != null && ns.StartsWith("Cinemachine")) Disable(b);
        }
    }

    private void DisableAll<T>() where T : Behaviour
    {
        foreach (T c in FindObjectsOfType<T>(true)) Disable(c);
    }

    private void Disable(Behaviour b)
    {
        if (b == null || !b.enabled) return;
        b.enabled = false;
        disabledBehaviours.Add(b);
    }

    private void Deactivate(GameObject go)
    {
        if (go == null || !go.activeSelf) return;
        go.SetActive(false);
        deactivatedObjects.Add(go);
    }

    /// <summary>
    /// Devolve a cena ao estado de jogo: personagens na posição original, câmera, Player,
    /// HUD, IA e música do jogo. Como os scripts de gameplay foram desligados antes do Start,
    /// o Start deles roda agora, como se o jogo estivesse começando.
    /// </summary>
    private void RestoreGameplay()
    {
        // Some com a câmera da cutscene antes de tudo, para o Camera.main voltar a ser a do jogo.
        if (cameraObject != null) { cameraObject.SetActive(false); Destroy(cameraObject); }
        if (volumeObject != null) { volumeObject.SetActive(false); Destroy(volumeObject); }

        foreach (Actor a in allActors)
        {
            if (a.root == null) continue;
            if (a.agent != null && a.agent.enabled && a.agent.isOnNavMesh)
            {
                a.agent.ResetPath();
                a.agent.isStopped = false;
                a.agent.Warp(a.startPosition);
            }
            a.root.SetPositionAndRotation(a.startPosition, a.startRotation);
            if (a.body != null) a.body.isKinematic = a.bodyWasKinematic;
            if (a.animator != null)
            {
                a.animator.Rebind(); // volta ao estado inicial (Idle), zera bools e triggers
                a.animator.Update(0f);
            }
        }

        foreach (GameObject go in deactivatedObjects)
        {
            if (go != null) go.SetActive(true);
        }
        foreach (Behaviour b in disabledBehaviours)
        {
            if (b != null) b.enabled = true;
        }
        deactivatedObjects.Clear();
        disabledBehaviours.Clear();
    }

    private void SetupCamera()
    {
        Camera source = Camera.main;

        var go = new GameObject("Cutscene Camera");
        cam = go.AddComponent<Camera>();
        if (source != null)
        {
            cam.CopyFrom(source);
            UniversalAdditionalCameraData src = source.GetUniversalAdditionalCameraData();
            UniversalAdditionalCameraData dst = cam.GetUniversalAdditionalCameraData();
            dst.antialiasing = src.antialiasing;
            dst.antialiasingQuality = src.antialiasingQuality;
            dst.volumeLayerMask = src.volumeLayerMask;
            dst.renderShadows = src.renderShadows;
            dst.dithering = true;
            Deactivate(source.gameObject); // some também com o canhão do jogador
        }
        cameraObject = go;

        cam.GetUniversalAdditionalCameraData().renderPostProcessing = true;
        cam.nearClipPlane = 0.05f;
        cam.fieldOfView = 50f;
        go.tag = "MainCamera";
        go.AddComponent<AudioListener>();
        camRot = cam.transform.rotation;
    }

    private void SetupPostProcessing()
    {
        var go = new GameObject("Cutscene Volume");
        volumeObject = go;
        var volume = go.AddComponent<Volume>();
        volume.isGlobal = true;
        volume.priority = 100f;
        profile = ScriptableObject.CreateInstance<VolumeProfile>();
        volume.profile = profile;

        vignette = profile.Add<Vignette>();
        vignette.intensity.Override(0.38f);
        vignette.smoothness.Override(0.45f);
        vignette.color.Override(Color.black);

        colorAdjust = profile.Add<ColorAdjustments>();
        colorAdjust.colorFilter.Override(Color.white);
        colorAdjust.postExposure.Override(0f);
        colorAdjust.saturation.Override(0f);
        colorAdjust.contrast.Override(12f);

        chroma = profile.Add<ChromaticAberration>();
        chroma.intensity.Override(0.08f);

        FilmGrain grain = profile.Add<FilmGrain>();
        grain.type.Override(FilmGrainLookup.Medium1);
        grain.intensity.Override(0.22f);
        grain.response.Override(0.8f);

        dof = profile.Add<DepthOfField>();
        dof.mode.Override(DepthOfFieldMode.Bokeh);
        dof.focusDistance.Override(5f);
        dof.focalLength.Override(50f);
        dof.aperture.Override(5.6f);
    }

    private void UpdatePostProcessing()
    {
        if (profile == null) return;

        float pulse = 0.5f - 0.5f * Mathf.Cos(Time.time * Mathf.PI); // período de 2 s, igual à sirene
        Color alert = Color.Lerp(Color.white, new Color(1f, 0.5f, 0.45f), pulse * alertBlend);
        colorAdjust.colorFilter.value = alert * gradeFilter;
        colorAdjust.postExposure.value = gradeExposure;
        colorAdjust.saturation.value = gradeSaturation;
        chroma.intensity.value = Mathf.Clamp01(0.08f + chromaKick);
        vignette.intensity.value = 0.36f + 0.1f * pulse * alertBlend;
        dof.focusDistance.value = Mathf.Max(0.3f, focusDistance);
        dof.aperture.value = Mathf.Lerp(dof.aperture.value, dofAperture, Time.deltaTime * 3f);
    }

    private void SetupAudio()
    {
        musicSource = gameObject.AddComponent<AudioSource>();
        musicSource.playOnAwake = false;
        musicSource.loop = true;
        musicSource.spatialBlend = 0f;

        sirenSource = gameObject.AddComponent<AudioSource>();
        sirenSource.playOnAwake = false;
        sirenSource.loop = false;
        sirenSource.spatialBlend = 0f;

        sirenClip = sirenOverride != null ? sirenOverride : MakeSiren();
        sirenSource.loop = sirenOverride != null; // áudio externo pode ser curto: repete até sumir
        boomClip = MakeBoom();
        droneClip = MakeDrone();
        sirenSource.clip = sirenClip;
    }

    // ───────────────────────────────────────────────────────────── roteiro

    private IEnumerator Sequence()
    {
        SetAlpha(fade, 1f);
        StartCoroutine(Bars(true, 1.4f));
        StartCoroutine(Tween(0f, 0.55f, 1.5f, a => skipHint.alpha = allowSkip ? a : 0f));

        // 1. Cartão de alerta (enquanto isso os planos de câmera são calculados).
        sirenSource.volume = 0f;
        sirenSource.Play();
        StartCoroutine(FadeAudio(sirenSource, sirenVolume, 1.2f));
        StartCoroutine(AlertCard(3.6f));
        float cardStart = Time.time;
        yield return StartCoroutine(Plan());
        while (Time.time - cardStart < 3.8f) yield return null;

        if (music != null)
        {
            musicSource.clip = music;
            musicSource.volume = 0f;
            musicSource.Play();
            StartCoroutine(FadeAudio(musicSource, musicVolume, 4f));
        }

        alertBlend = 1f;
        StartCoroutine(Tween(1f, 0f, 1.3f, a => SetAlpha(fade, a)));

        // 2. Plano de estabelecimento: a nave em alerta vermelho.
        if (introShot != null)
        {
            ShowSubtitle(lineArrival, introShot.duration - 0.3f);
            yield return PlayShot(introShot);
        }

        // 3. Inimigo 1: aproximação em contra-plongée.
        if (enemyPushIn != null)
        {
            FaceTowards(enemyPushIn.a, enemyPushIn.shot.Eval(0.5f), 8f);
            ShowSubtitle(lineSectors, enemyPushIn.shot.duration - 0.3f);
            dofAperture = 3.5f;
            yield return PlayShot(enemyPushIn.shot);
        }

        // 4. Grupo de inimigos: órbita lenta.
        if (enemyGroup != null)
        {
            Vector3 camMid = enemyGroup.shot.Eval(0.5f);
            FaceTowards(enemyGroup.a, camMid, 0f);
            if (enemyGroup.b != null) FaceTowards(enemyGroup.b, camMid, 0f);
            ShowSubtitle(lineEverywhere, enemyGroup.shot.duration - 0.3f);
            dofAperture = 5.6f;
            yield return PlayShot(enemyGroup.shot);
        }

        // 5. Inimigo 2: vira para a câmera e avança.
        if (enemyCharge != null)
        {
            yield return PlayChargeShot(enemyCharge);
        }

        // Corte seco: flash + escuridão, sirene some.
        StartCoroutine(FadeAudio(sirenSource, 0f, 1.0f));
        StartCoroutine(Tween(alertBlend, 0f, 0.4f, v => alertBlend = v));
        SetAlpha(flash, 0.85f);
        StartCoroutine(Tween(0.85f, 0f, 0.18f, a => SetAlpha(flash, a)));
        SetAlpha(fade, 1f);
        if (subtitleRoutine != null) StopCoroutine(subtitleRoutine);
        subtitle.alpha = 0f;
        yield return new WaitForSeconds(0.9f);

        // 6. Boss.
        gradeFilter = new Color(0.86f, 0.92f, 1f);
        gradeSaturation = -10f;
        dofAperture = 4f;

        if (boss != null && bossReveal != null)
        {
            PlayOneShot(droneClip, 0.9f, 1f);
            StartCoroutine(Tween(1f, 0f, 1.0f, a => SetAlpha(fade, a)));
            StartCoroutine(Tween(-2.4f, 0f, 3.2f, v => gradeExposure = v));
            FaceTowards(boss, bossReveal.Eval(0.5f), 6f);
            ShowSubtitle(lineBoss, bossReveal.duration - 0.3f);
            yield return PlayShot(bossReveal);
        }
        else
        {
            StartCoroutine(Tween(1f, 0f, 1.0f, a => SetAlpha(fade, a)));
        }

        if (boss != null && bossCloseUp != null)
        {
            yield return PlayBossCloseUp();
        }

        if (boss != null && bossLeap != null)
        {
            yield return PlayBossLeap();
        }

        // 7. Missão.
        dofAperture = 5.6f;
        StartCoroutine(Tween(0f, -35f, 1.5f, v => gradeSaturation = v));
        StartCoroutine(Tween(0f, -0.5f, 1.5f, v => gradeExposure = v));

        if (boss != null && bossMission != null)
        {
            FaceTowards(boss, bossMission.Eval(0.5f), 20f);
            StartCoroutine(Mission(bossMission.duration));
            yield return PlayShot(bossMission);
        }
        else
        {
            StartCoroutine(Tween(fade.color.a, 0.85f, 0.8f, a => SetAlpha(fade, a)));
            yield return Mission(7f);
        }

        yield return End(1.6f);
    }

    private IEnumerator PlayChargeShot(ActorShot plan)
    {
        Actor e = plan.a;
        Vector3 camMid = plan.shot.Eval(0.5f);
        float targetYaw = YawTowards(e.root.position, camMid);
        float yaw = targetYaw + 110f;
        e.root.rotation = Quaternion.Euler(0f, yaw, 0f);

        ShowSubtitle(lineHunt, plan.shot.duration - 0.2f);
        dofAperture = 3.2f;

        bool roared = false, running = false, arrived = false;
        float runStart = 0f;

        void Tick(float t, float el)
        {
            if (!running && el > 0.55f)
            {
                yaw = Mathf.MoveTowardsAngle(yaw, targetYaw, 300f * Time.deltaTime);
                e.root.rotation = Quaternion.Euler(0f, yaw, 0f);
            }

            if (!roared && el > 0.8f)
            {
                roared = true;
                PlayOneShot(alienSound, sfxVolume, 0.7f);
            }

            if (plan.canRun && !running && el > 1.3f)
            {
                running = true;
                runStart = el;
                SetBool(e, "isChasing", true);
                e.agent.isStopped = false;
                e.agent.SetDestination(plan.runTarget);
            }

            if (running && !arrived && el - runStart > 0.25f && !e.agent.pathPending &&
                e.agent.remainingDistance <= Mathf.Max(0.35f, e.agent.stoppingDistance + 0.1f))
            {
                arrived = true;
            }
        }

        yield return PlayShot(plan.shot, Tick, () => arrived);

        if (running)
        {
            if (e.agent.isOnNavMesh)
            {
                e.agent.isStopped = true;
                e.agent.ResetPath();
            }
            SetBool(e, "isChasing", false);
        }
        dofAperture = 5.6f;
    }

    private IEnumerator PlayBossCloseUp()
    {
        FaceTowards(boss, bossCloseUp.Eval(0.5f), 4f);
        dofAperture = 2.4f;
        bool gestured = false, roared = false;

        void Tick(float t, float el)
        {
            if (!gestured && el > 0.45f)
            {
                gestured = true;
                SetTrigger(boss, "spawn");
            }

            if (!roared && el > 0.75f)
            {
                roared = true;
                PlayOneShot(alienSound, 1f, 0.5f);
                PlayOneShot(boomClip, 0.35f, 1.4f);
                shake = 0.45f;
                chromaKick = 0.35f;
            }
        }

        yield return PlayShot(bossCloseUp, Tick);
        dofAperture = 4f;
    }

    private IEnumerator PlayBossLeap()
    {
        FaceTowards(boss, bossLeap.Eval(0.5f), 4f);
        Vector3 basePos = boss.root.position;
        const float prepareAt = 0.6f, prepareTime = 0.55f, airTime = 0.85f;
        bool prepared = false, launched = false, landed = false;

        void Impact(float el)
        {
            shake = 1.4f;
            chromaKick = 0.9f;
            PlayOneShot(boomClip, 1f, 1f);
            PlayOneShot(alienSound, 0.8f, 0.42f);
            SetAlpha(flash, 0.5f);
            StartCoroutine(Tween(0.5f, 0f, 0.3f, a => SetAlpha(flash, a)));
            StartCoroutine(TitleCard(Mathf.Max(2f, bossLeap.duration - el - 0.15f)));
        }

        void Tick(float t, float el)
        {
            if (!prepared && el >= prepareAt)
            {
                prepared = true;
                SetTrigger(boss, "prepareJump");
            }

            if (bossJumpHeight > 0.5f)
            {
                if (!launched && el >= prepareAt + prepareTime)
                {
                    launched = true;
                    SetBool(boss, "isAirborne", true);
                    PlayOneShot(alienSound, 0.5f, 0.6f);
                }

                if (launched && !landed)
                {
                    float k = Mathf.Clamp01((el - prepareAt - prepareTime) / airTime);
                    boss.root.position = basePos + Vector3.up * (Mathf.Sin(k * Mathf.PI) * bossJumpHeight);
                    if (k >= 1f)
                    {
                        landed = true;
                        boss.root.position = basePos;
                        SetBool(boss, "isAirborne", false);
                        Impact(el);
                    }
                }
            }
            else if (!landed && el >= prepareAt + prepareTime)
            {
                // Sem espaço para pular: só o "pisão" no lugar.
                landed = true;
                SetBool(boss, "isAirborne", false);
                Impact(el);
            }
        }

        yield return PlayShot(bossLeap, Tick);
        boss.root.position = basePos;
    }

    // ───────────────────────────────────────────────────────────── planejamento dos planos

    private IEnumerator Plan()
    {
        yield return null; // deixa NavMeshSurface e Animators inicializarem

        BuildBoxes();
        navAvailable = NavMesh.CalculateTriangulation().vertices.Length > 0;
        foreach (Actor a in allActors) MeasureActor(a);
        yield return null;

        introShot = PlanIntro();
        Log("Intro", introShot != null);
        yield return null;

        foreach (Actor e in enemies)
        {
            SetRegion(e.Ground, 22f);
            e.openYaw = OpenYaw(e.Chest, new[] { e }, 9f, out e.openScore);
        }
        enemies.Sort((x, y) => y.openScore.CompareTo(x.openScore));
        yield return null;

        var used = new HashSet<Actor>();
        enemyPushIn = PlanPushIn(used);
        Log("Inimigo (aproximação)", enemyPushIn != null);
        yield return null;

        enemyGroup = PlanGroup(used);
        Log("Inimigos (grupo)", enemyGroup != null);
        yield return null;

        enemyCharge = PlanCharge(used);
        Log("Inimigo (avanço)", enemyCharge != null);
        yield return null;

        if (boss != null) PlanBoss();
    }

    private void Log(string name, bool ok)
    {
        if (debugLog) Debug.Log($"[IntroCutscene] {name}: {(ok ? "OK" : "pulado (sem ângulo seguro)")}");
    }

    private Shot PlanIntro()
    {
        if (!hasIntroEye) return null;

        SetRegion(introEye, 30f);
        float floorY = FloorBelow(introEye, null, introEye.y - 1.7f);
        float maxH = CeilingHeight(new Vector3(introEye.x, floorY, introEye.z), null);

        // Prefere a direção para onde o jogador olha, se ela tiver espaço; senão a mais aberta.
        Vector3 eye = new Vector3(introEye.x, floorY + Mathf.Min(1.6f, maxH - 0.1f), introEye.z);
        float yaw = OpenYaw(eye, null, 14f, out float clear);
        float lookClear = CastWorld(eye, eye + Dir(introYaw) * 14f, null) * 14f;
        if (lookClear >= Mathf.Min(clear, 8f)) { yaw = introYaw; clear = lookClear; }

        Vector3 fwd = Dir(yaw);
        for (float travel = Mathf.Clamp(clear - 2f, 0f, 5f); travel >= 0f; travel -= 1f)
        {
            Vector3 pivot = eye + fwd * 20f;
            var s = new Shot
            {
                pivot = pivot,
                floorY = floorY,
                yawA = yaw + 180f,
                yawB = yaw + 180f + 2.5f,
                distA = 20f,
                distB = 20f - travel,
                hA = eye.y - floorY,
                hB = eye.y - floorY - 0.1f,
                fovA = 56f,
                fovB = 52f,
                duration = 6f,
                handheld = 0.45f,
            };
            Vector3 near = eye + fwd * Mathf.Clamp(clear - 0.5f, 0.5f, 6f);
            near.y = floorY + 1.3f;
            if (!ValidShot(s, new[] { near }, null, maxH, false)) continue;

            s.look = t => eye + fwd * 12f + Vector3.up * (-0.25f + 0.1f * t);
            return s;
        }
        return null;
    }

    private ActorShot PlanPushIn(HashSet<Actor> used)
    {
        foreach (Actor e in enemies)
        {
            if (used.Contains(e)) continue;
            SetRegion(e.Ground, 22f);
            float k = Mathf.Clamp(e.height / 1.9f, 0.8f, 2f);
            var spec = new ShotSpec
            {
                distA = 4.3f * k, distB = 2.5f * k,
                hA = 0.6f, hB = 0.85f,
                span = 12f, fovA = 40f, fovB = 33f,
                duration = 4.8f, handheld = 0.25f,
                minDist = e.radius + 1.2f,
            };
            Actor ee = e;
            Shot s = Frame(spec, e.Ground, e.floorY, e.maxCamHeight, e.openYaw, new[] { e.Head, e.Chest }, new[] { e }, 70f);
            if (s == null) continue;

            s.look = t => Vector3.Lerp(ee.Chest, ee.Head, 0.45f + 0.35f * t);
            used.Add(e);
            return new ActorShot { shot = s, a = e };
        }
        return null;
    }

    private ActorShot PlanGroup(HashSet<Actor> used)
    {
        var pairs = new List<(Actor a, Actor b, float score)>();
        for (int i = 0; i < enemies.Count; i++)
        {
            for (int j = i + 1; j < enemies.Count; j++)
            {
                Actor a = enemies[i], b = enemies[j];
                if (used.Contains(a) || used.Contains(b)) continue;
                if (Mathf.Abs(a.floorY - b.floorY) > 0.6f) continue;
                float d = Flat(a.Ground - b.Ground).magnitude;
                if (d < 1.8f || d > 10f) continue;
                pairs.Add((a, b, a.openScore + b.openScore - d * 0.3f));
            }
        }
        pairs.Sort((x, y) => y.score.CompareTo(x.score));

        float floorPenalty = enemyPushIn != null ? enemyPushIn.a.floorY : float.NaN;
        // Prefere um andar diferente do plano anterior, para mostrar a nave toda tomada.
        pairs.Sort((x, y) =>
        {
            int fx = Mathf.Abs(x.a.floorY - floorPenalty) < 0.6f ? 1 : 0;
            int fy = Mathf.Abs(y.a.floorY - floorPenalty) < 0.6f ? 1 : 0;
            return fx != fy ? fx.CompareTo(fy) : y.score.CompareTo(x.score);
        });

        foreach (var p in pairs)
        {
            Vector3 mid = (p.a.Ground + p.b.Ground) * 0.5f;
            SetRegion(mid, 24f);
            if (CastWorld(p.a.Chest, p.b.Chest, new[] { p.a, p.b }) < 0.999f) continue;

            float d = Flat(p.a.Ground - p.b.Ground).magnitude;
            float lineYaw = YawOf(p.b.Ground - p.a.Ground);
            float maxH = Mathf.Min(p.a.maxCamHeight, p.b.maxCamHeight);
            float dist = Mathf.Max(4.8f, d * 0.55f + 3.6f);
            var spec = new ShotSpec
            {
                distA = dist, distB = dist * 0.88f,
                hA = 2.3f, hB = 1.9f,
                span = 28f, fovA = 50f, fovB = 45f,
                duration = 5f, handheld = 0.35f,
                minDist = d * 0.5f + 1.6f,
            };

            // Testa os dois lados perpendiculares à linha entre eles, o mais aberto primeiro.
            float yaw1 = lineYaw + 90f, yaw2 = lineYaw - 90f;
            Vector3 midChest = mid + Vector3.up * 1.3f;
            float c1 = CastWorld(midChest, midChest + Dir(yaw1) * 8f, new[] { p.a, p.b });
            float c2 = CastWorld(midChest, midChest + Dir(yaw2) * 8f, new[] { p.a, p.b });
            if (c2 > c1) { float tmp = yaw1; yaw1 = yaw2; yaw2 = tmp; }

            var focus = new[] { p.a.Chest, p.b.Chest };
            var subjects = new[] { p.a, p.b };
            Shot s = Frame(spec, mid, mid.y, maxH, yaw1, focus, subjects, 45f)
                     ?? Frame(spec, mid, mid.y, maxH, yaw2, focus, subjects, 45f);
            if (s == null) continue;

            Actor a = p.a, b = p.b;
            s.look = t => (a.Chest + b.Chest) * 0.5f;
            used.Add(a);
            used.Add(b);
            return new ActorShot { shot = s, a = a, b = b };
        }

        // Nenhuma dupla serve: órbita num inimigo só.
        foreach (Actor e in enemies)
        {
            if (used.Contains(e)) continue;
            SetRegion(e.Ground, 22f);
            var spec = new ShotSpec
            {
                distA = 4.5f, distB = 4f,
                hA = 2.2f, hB = 1.8f,
                span = 30f, fovA = 46f, fovB = 42f,
                duration = 5f, handheld = 0.35f,
                minDist = e.radius + 1.5f,
            };
            Shot s = Frame(spec, e.Ground, e.floorY, e.maxCamHeight, e.openYaw, new[] { e.Chest, e.Head }, new[] { e }, 90f);
            if (s == null) continue;
            Actor ee = e;
            s.look = t => ee.Chest;
            used.Add(e);
            return new ActorShot { shot = s, a = e };
        }
        return null;
    }

    private ActorShot PlanCharge(HashSet<Actor> used)
    {
        float prevFloor = enemyPushIn != null ? enemyPushIn.a.floorY : float.NaN;
        ActorShot fallback = null;

        for (int pass = 0; pass < 2; pass++)
        {
            foreach (Actor e in enemies)
            {
                if (used.Contains(e)) continue;
                if (pass == 0 && Mathf.Abs(e.floorY - prevFloor) < 0.6f) continue; // prefere outro andar

                SetRegion(e.Ground, 22f);
                var spec = new ShotSpec
                {
                    distA = 6.8f, distB = 6.2f,
                    hA = 1.5f, hB = 1.45f,
                    span = 5f, fovA = 40f, fovB = 37f,
                    duration = 3.6f, handheld = 0.3f,
                    minDist = 3.2f,
                };
                Shot s = Frame(spec, e.Ground, e.floorY, e.maxCamHeight, e.openYaw, new[] { e.Chest, e.Head }, new[] { e }, 40f);
                if (s == null) continue;

                Actor ee = e;
                s.look = t => ee.Chest;
                var plan = new ActorShot { shot = s, a = e };

                // Avanço até ~3 m da câmera, só se houver caminho reto no NavMesh.
                Vector3 camEnd = s.Eval(1f);
                Vector3 toCam = Flat(camEnd - e.Ground);
                float camDist = toCam.magnitude;
                if (e.agent != null && e.agent.enabled && e.agent.isOnNavMesh && camDist > 4.8f)
                {
                    Vector3 dest = e.Ground + toCam.normalized * (camDist - 3.1f);
                    if (NavMesh.SamplePosition(dest, out NavMeshHit hit, 0.6f, NavMesh.AllAreas))
                    {
                        var path = new NavMeshPath();
                        float straight = Vector3.Distance(e.Ground, hit.position);
                        if (NavMesh.CalculatePath(e.root.position, hit.position, NavMesh.AllAreas, path) &&
                            path.status == NavMeshPathStatus.PathComplete &&
                            PathLength(path) < straight * 1.15f + 0.3f &&
                            Flat(hit.position - camEnd).magnitude > 2.6f)
                        {
                            plan.canRun = true;
                            plan.runTarget = hit.position;
                        }
                    }
                }

                if (plan.canRun)
                {
                    used.Add(e);
                    return plan;
                }
                fallback ??= plan;
            }
        }

        if (fallback != null) used.Add(fallback.a);
        return fallback;
    }

    private void PlanBoss()
    {
        Actor b = boss;
        SetRegion(b.Ground, 32f);
        b.openYaw = OpenYaw(b.Chest, new[] { b }, 14f, out b.openScore);
        float h = b.height;
        var subjects = new[] { b };

        // Plano 1: revelação de baixo para cima.
        var reveal = new ShotSpec
        {
            distA = Mathf.Max(8.5f, h * 3.2f), distB = Mathf.Max(6.2f, h * 2.4f),
            hA = 0.5f, hB = 0.7f,
            span = 14f, fovA = 38f, fovB = 31f,
            duration = 5.6f, handheld = 0.25f,
            minDist = b.radius + 2.5f,
        };
        bossReveal = Frame(reveal, b.Ground, b.floorY, b.maxCamHeight, b.openYaw, new[] { b.Chest, b.Head }, subjects, 80f);
        if (bossReveal != null)
        {
            bossReveal.look = t => Vector3.Lerp(b.Chest, b.Head, Ease(t));
        }
        Log("Boss (revelação)", bossReveal != null);

        float baseYaw = bossReveal != null ? bossReveal.MidYaw : b.openYaw;

        // Plano 2: close no rosto, gesto de invocação.
        float headH = b.Head.y - b.floorY;
        float closeH = Mathf.Clamp(headH - 0.1f, minCameraHeight, b.maxCamHeight - 0.05f);
        var close = new ShotSpec
        {
            distA = Mathf.Max(b.radius + 1.4f, h * 0.95f), distB = Mathf.Max(b.radius + 1.2f, h * 0.85f),
            hA = closeH, hB = Mathf.Min(closeH + 0.08f, b.maxCamHeight - 0.05f),
            span = 10f, fovA = 30f, fovB = 26f,
            duration = 3.4f, handheld = 0.2f,
            minDist = b.radius + 0.9f,
        };
        bossCloseUp = Frame(close, b.Ground, b.floorY, b.maxCamHeight, baseYaw, new[] { b.Head }, subjects, 50f);
        if (bossCloseUp != null) bossCloseUp.look = t => b.Head;
        Log("Boss (close)", bossCloseUp != null);

        // Plano 3: salto e impacto.
        float upClear = CastWorld(b.Head, b.Head + Vector3.up * 8f, subjects) * 8f;
        bossJumpHeight = Mathf.Clamp(upClear - 0.6f, 0f, 3.2f);
        if (bossJumpHeight < 1f) bossJumpHeight = 0f;
        var leap = new ShotSpec
        {
            distA = Mathf.Max(7.5f, h * 3.6f), distB = Mathf.Max(7.2f, h * 3.4f),
            hA = 1.0f, hB = 1.05f,
            span = 6f, fovA = 48f, fovB = 46f,
            duration = 5.8f, handheld = 0.3f,
            minDist = b.radius + 3f,
        };
        var leapFocus = new[] { b.Chest, b.Chest + Vector3.up * bossJumpHeight, b.Head + Vector3.up * bossJumpHeight };
        bossLeap = Frame(leap, b.Ground, b.floorY, b.maxCamHeight, baseYaw, leapFocus, subjects, 60f);
        if (bossLeap == null && bossJumpHeight > 0f)
        {
            bossJumpHeight = 0f; // sem ângulo que mostre o salto inteiro: faz só o pisão
            bossLeap = Frame(leap, b.Ground, b.floorY, b.maxCamHeight, baseYaw, new[] { b.Chest, b.Head }, subjects, 60f);
        }
        if (bossLeap != null) bossLeap.look = t => b.root.position + Vector3.up * (h * 0.6f);
        Log("Boss (salto)", bossLeap != null);

        // Plano 4: órbita lenta durante a missão.
        var orbit = new ShotSpec
        {
            distA = Mathf.Max(6.5f, h * 3f), distB = Mathf.Max(7.1f, h * 3.3f),
            hA = 1.7f, hB = 2.0f,
            span = 26f, fovA = 44f, fovB = 42f,
            duration = 7.5f, handheld = 0.25f,
            minDist = b.radius + 2.5f,
        };
        bossMission = Frame(orbit, b.Ground, b.floorY, b.maxCamHeight, baseYaw + 30f, new[] { b.Chest }, subjects, 120f);
        if (bossMission != null) bossMission.look = t => b.Chest;
        Log("Boss (missão)", bossMission != null);
    }

    /// <summary>
    /// Procura um movimento de câmera válido em volta do pivô: primeiro o ângulo pedido, depois
    /// ângulos cada vez mais desviados e distâncias menores. Primeiro com NavMesh obrigatório,
    /// depois sem (caso a área não tenha NavMesh).
    /// </summary>
    private Shot Frame(ShotSpec spec, Vector3 pivot, float floorY, float maxH, float baseYaw,
                       Vector3[] focus, Actor[] subjects, float maxDeviation)
    {
        float[] offsets = { 0f, 15f, -15f, 30f, -30f, 45f, -45f, 65f, -65f, 90f, -90f, 120f, -120f, 150f, -150f, 180f };
        float[] scales = { 1f, 0.85f, 0.7f, 0.56f, 0.45f };

        for (int strict = 1; strict >= 0; strict--)
        {
            if (strict == 0 && !navAvailable) break;
            foreach (float scale in scales)
            {
                foreach (float off in offsets)
                {
                    if (Mathf.Abs(off) > maxDeviation) continue;
                    float yaw = baseYaw + off;
                    var s = new Shot
                    {
                        pivot = pivot,
                        floorY = floorY,
                        yawA = yaw - spec.span * 0.5f,
                        yawB = yaw + spec.span * 0.5f,
                        distA = Mathf.Max(spec.minDist, spec.distA * scale),
                        distB = Mathf.Max(spec.minDist, spec.distB * scale),
                        hA = Mathf.Clamp(spec.hA, minCameraHeight, maxH - 0.05f),
                        hB = Mathf.Clamp(spec.hB, minCameraHeight, maxH - 0.05f),
                        fovA = spec.fovA,
                        fovB = spec.fovB,
                        duration = spec.duration,
                        handheld = spec.handheld,
                    };
                    if (ValidShot(s, focus, subjects, maxH, strict == 1)) return s;
                }
            }
        }
        return null;
    }

    private bool ValidShot(Shot s, Vector3[] focus, Actor[] subjects, float maxH, bool strictNav)
    {
        const int samples = 16;
        for (int i = 0; i <= samples; i++)
        {
            Vector3 p = s.Eval(i / (float)samples);
            if (!PointClear(p, s.floorY, maxH, strictNav && navAvailable)) return false;
            foreach (Vector3 f in focus)
            {
                if ((p - f).sqrMagnitude < 0.8f * 0.8f) return false;
                if (CastWorld(f, p, subjects) < 0.999f) return false;
            }
        }
        return true;
    }

    // ───────────────────────────────────────────────────────────── geometria / anti-clipping

    private void BuildBoxes()
    {
        allBoxes.Clear();
        foreach (MeshRenderer r in FindObjectsOfType<MeshRenderer>())
        {
            if (!r.enabled) continue;
            if (IsActorPart(r.transform)) continue;
            // Malhas com collider já são cobertas pela física (mais precisa).
            if (r.GetComponent<Collider>() != null) continue;
            if (r.transform.parent != null && r.transform.parent.GetComponent<Collider>() != null) continue;

            MeshFilter mf = r.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) continue;

            Bounds wb = r.bounds;
            if (wb.size.x > 40f || wb.size.y > 40f || wb.size.z > 40f) continue;

            Matrix4x4 l2w = r.transform.localToWorldMatrix;
            float sx = l2w.GetColumn(0).magnitude, sy = l2w.GetColumn(1).magnitude, sz = l2w.GetColumn(2).magnitude;
            if (sx < 1e-4f || sy < 1e-4f || sz < 1e-4f) continue;

            allBoxes.Add(new Box
            {
                worldToLocal = r.transform.worldToLocalMatrix,
                local = mf.sharedMesh.bounds,
                invScale = new Vector3(1f / sx, 1f / sy, 1f / sz),
                world = wb,
            });
        }
    }

    private bool IsActorPart(Transform t)
    {
        foreach (Actor a in allActors)
        {
            if (t.IsChildOf(a.root)) return true;
        }
        return false;
    }

    private void SetRegion(Vector3 center, float radius)
    {
        boxes.Clear();
        float r2 = radius * radius;
        foreach (Box b in allBoxes)
        {
            if (b.world.SqrDistance(center) <= r2) boxes.Add(b);
        }
    }

    private void MeasureActor(Actor a)
    {
        bool any = false;
        Bounds bb = new Bounds(a.root.position + Vector3.up, new Vector3(1f, 2f, 1f));
        foreach (Renderer r in a.renderers)
        {
            if (r == null || !r.enabled) continue;
            if (!any) { bb = r.bounds; any = true; }
            else bb.Encapsulate(r.bounds);
        }
        a.bounds = bb;
        a.height = Mathf.Clamp(bb.max.y - a.root.position.y, 1f, 12f);
        a.radius = Mathf.Clamp(Mathf.Max(bb.extents.x, bb.extents.z), 0.3f, 4f);

        SetRegion(a.root.position, 20f);
        var self = new[] { a };
        a.floorY = FloorBelow(a.root.position, self, a.root.position.y);
        a.maxCamHeight = CeilingHeight(a.Ground, self);
    }

    private float FloorBelow(Vector3 p, Actor[] ignore, float fallback)
    {
        Vector3 from = p + Vector3.up * 1f;
        float frac = CastWorld(from, from + Vector3.down * 4f, ignore, false);
        if (frac >= 1f) return fallback;
        float y = from.y - frac * 4f;
        return Mathf.Abs(y - fallback) < 0.6f ? y : fallback;
    }

    /// <summary>Altura máxima de câmera (acima do chão) antes do teto, que não tem collider.</summary>
    private float CeilingHeight(Vector3 ground, Actor[] ignore)
    {
        Vector3 from = ground + Vector3.up * 1f;
        float clear = CastWorld(from, from + Vector3.up * 9f, ignore, false) * 9f;
        return Mathf.Clamp(clear + 1f - 0.6f, 1.2f, 6f);
    }

    /// <summary>
    /// Lança um segmento contra a física e contra as caixas das malhas sem collider.
    /// Retorna a fração livre do segmento (1 = totalmente livre).
    /// </summary>
    private float CastWorld(Vector3 a, Vector3 b, Actor[] ignore, bool actorsBlock = true)
    {
        Vector3 d = b - a;
        float len = d.magnitude;
        if (len < 1e-4f) return 1f;
        Vector3 dir = d / len;
        float best = len;

        int n = Physics.RaycastNonAlloc(a, dir, hitBuffer, len, ~0, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            if (actorColliders.Contains(hitBuffer[i].collider)) continue;
            if (hitBuffer[i].distance < best) best = hitBuffer[i].distance;
        }

        foreach (Box box in boxes)
        {
            if (box.Contains(a, 0f)) continue;
            if (box.Segment(a, b, out float t) && t * len < best) best = t * len;
        }

        if (actorsBlock)
        {
            foreach (Actor act in allActors)
            {
                if (ignore != null && Array.IndexOf(ignore, act) >= 0) continue;
                if (act.bounds.Contains(a)) continue;
                if (act.bounds.IntersectRay(new Ray(a, dir), out float dist) && dist >= 0f && dist < best) best = dist;
            }
        }

        return best / len;
    }

    private bool PointClear(Vector3 p, float floorY, float maxH, bool requireNav)
    {
        float h = p.y - floorY;
        if (h < minCameraHeight - 0.01f || h > maxH + 0.01f) return false;

        if (requireNav)
        {
            if (!NavMesh.SamplePosition(new Vector3(p.x, floorY + 0.1f, p.z), out NavMeshHit hit, 1.3f, NavMesh.AllAreas)) return false;
            if (Mathf.Abs(hit.position.y - floorY) > 0.8f) return false;
            if (Flat(hit.position - p).magnitude > 1.3f) return false;
        }

        int n = Physics.OverlapSphereNonAlloc(p, cameraRadius, overlapBuffer, ~0, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            if (!actorColliders.Contains(overlapBuffer[i])) return false;
        }

        foreach (Box box in boxes)
        {
            if (box.Contains(p, cameraRadius)) return false;
        }

        foreach (Actor a in allActors)
        {
            Bounds bb = a.bounds;
            bb.Expand(0.7f);
            if (bb.Contains(p)) return false;
        }
        return true;
    }

    private float OpenYaw(Vector3 origin, Actor[] ignore, float maxDist, out float score)
    {
        const int N = 24;
        var d = new float[N];
        for (int i = 0; i < N; i++)
        {
            d[i] = CastWorld(origin, origin + Dir(i * 15f) * maxDist, ignore) * maxDist;
        }

        int best = 0;
        score = -1f;
        for (int i = 0; i < N; i++)
        {
            float s = Mathf.Min(d[i], Mathf.Min(d[(i + N - 1) % N], d[(i + 1) % N]));
            if (s > score) { score = s; best = i; }
        }
        return best * 15f;
    }

    // ───────────────────────────────────────────────────────────── execução dos planos

    private IEnumerator PlayShot(Shot s, Action<float, float> tick = null, Func<bool> endEarly = null)
    {
        if (s == null) yield break;
        float el = 0f;
        bool first = true;
        while (el < s.duration)
        {
            float t = el / s.duration;
            tick?.Invoke(t, el);
            ApplyCamera(s, t, first);
            first = false;
            yield return null;
            el += Time.deltaTime;
            if (endEarly != null && endEarly()) break;
        }
    }

    private void ApplyCamera(Shot s, float t, bool snap)
    {
        Vector3 pos = s.Eval(t);
        Vector3 target = s.look != null ? s.look(t) : s.pivot;
        Vector3 dir = target - pos;
        if (dir.sqrMagnitude < 1e-4f) dir = cam.transform.forward;
        Quaternion want = Quaternion.LookRotation(dir.normalized, Vector3.up);
        camRot = snap ? want : Quaternion.Slerp(camRot, want, 1f - Mathf.Exp(-9f * Time.deltaTime));

        // Câmera na mão (Perlin lento) + tremor de impacto. Só rotação: a posição validada não muda.
        float tt = Time.time;
        float hx = (Mathf.PerlinNoise(tt * 0.35f, 11.3f) - 0.5f) * 2f;
        float hy = (Mathf.PerlinNoise(37.1f, tt * 0.31f) - 0.5f) * 2f;
        float hz = (Mathf.PerlinNoise(tt * 0.27f, 71.7f) - 0.5f) * 2f;
        float sx = (Mathf.PerlinNoise(tt * 24f, 3.1f) - 0.5f) * 2f;
        float sy = (Mathf.PerlinNoise(5.7f, tt * 24f) - 0.5f) * 2f;
        Quaternion noise = Quaternion.Euler(
            hx * s.handheld + sx * shake * 2.4f,
            hy * s.handheld + sy * shake * 2.4f,
            hz * s.handheld * 0.5f + sx * shake * 0.9f);

        cam.transform.SetPositionAndRotation(pos, camRot * noise);
        cam.fieldOfView = Mathf.Lerp(s.fovA, s.fovB, Ease(t));
        focusDistance = Vector3.Distance(pos, target);
    }

    private static void FaceTowards(Actor a, Vector3 point, float yawOffset)
    {
        if (a == null) return;
        float yaw = YawTowards(a.root.position, point) + yawOffset;
        a.root.rotation = Quaternion.Euler(0f, yaw, 0f);
    }

    private static void SetBool(Actor a, string param, bool value)
    {
        if (a?.animator != null && HasParam(a.animator, param, AnimatorControllerParameterType.Bool))
            a.animator.SetBool(param, value);
    }

    private static void SetTrigger(Actor a, string param)
    {
        if (a?.animator != null && HasParam(a.animator, param, AnimatorControllerParameterType.Trigger))
            a.animator.SetTrigger(param);
    }

    private static bool HasParam(Animator animator, string name, AnimatorControllerParameterType type)
    {
        if (animator.runtimeAnimatorController == null) return false;
        foreach (AnimatorControllerParameter p in animator.parameters)
        {
            if (p.name == name && p.type == type) return true;
        }
        return false;
    }

    // ───────────────────────────────────────────────────────────── final / pular

    private void Skip()
    {
        if (ending) return;
        StopAllCoroutines();
        StartCoroutine(End(0.6f));
    }

    private IEnumerator End(float duration)
    {
        ending = true;
        StartCoroutine(FadeAudio(musicSource, 0f, duration));
        StartCoroutine(FadeAudio(sirenSource, 0f, duration * 0.8f));
        if (subtitleRoutine != null) StopCoroutine(subtitleRoutine);
        StartCoroutine(Tween(subtitle.alpha, 0f, duration * 0.5f, a => subtitle.alpha = a));
        StartCoroutine(Tween(skipHint.alpha, 0f, duration * 0.5f, a => skipHint.alpha = a));
        yield return Tween(fade.color.a, 1f, duration, a => SetAlpha(fade, a));
        yield return new WaitForSeconds(0.25f);

        if (LoadsNextScene)
        {
            SceneManager.LoadSceneAsync(nextScene);
            yield break;
        }

        // Continua nesta cena: esconde tudo da cutscene (atrás do preto) e devolve o jogo.
        titleBig.alpha = titleSmall.alpha = alertText.alpha = alertSub.alpha = 0f;
        missionGroup.alpha = 0f;
        barTop.sizeDelta = barBottom.sizeDelta = Vector2.zero;
        RestoreGameplay();

        yield return null; // deixa o Start do Player/câmera rodar antes de clarear
        yield return Tween(1f, 0f, 0.8f, a => SetAlpha(fade, a));

        if (uiObject != null) Destroy(uiObject);
        Destroy(gameObject);
    }

    // ───────────────────────────────────────────────────────────── interface

    private void BuildUI()
    {
        var root = new GameObject("Cutscene UI", typeof(RectTransform));
        uiObject = root;
        var canvas = root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 500;
        var scaler = root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 1f;
        Transform t = root.transform;

        // Cartão do boss (terço inferior).
        titleSmall = NewText("Boss Subtitle", t, 30f, TextAlignmentOptions.Center, Accent, FontStyles.Bold);
        Place(titleSmall.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, -205f), new Vector2(1600f, 50f));
        titleSmall.characterSpacing = 16f;
        titleBig = NewText("Boss Title", t, 100f, TextAlignmentOptions.Center, Color.white, FontStyles.Bold);
        Place(titleBig.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, -290f), new Vector2(1800f, 130f));
        titleBig.outlineWidth = 0.12f;
        titleBig.outlineColor = new Color32(0, 0, 0, 200);
        titleSmall.alpha = titleBig.alpha = 0f;

        // Painel de missão.
        Image panel = NewImage("Mission Panel", t, new Color(0f, 0f, 0f, 0.62f));
        missionGroup = panel.gameObject.AddComponent<CanvasGroup>();
        RectTransform prt = panel.rectTransform;
        prt.anchorMin = new Vector2(0f, 0.5f);
        prt.anchorMax = new Vector2(1f, 0.5f);
        prt.sizeDelta = new Vector2(0f, 150f + 90f * Mathf.Max(1, missionLines.Length) + 110f);
        prt.anchoredPosition = Vector2.zero;
        float top = prt.sizeDelta.y * 0.5f;

        Image line = NewImage("Accent Line", prt, Accent);
        Place(line.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, top - 40f), new Vector2(140f, 4f));
        missionHeader = NewText("Mission Header", prt, 32f, TextAlignmentOptions.Center, Accent, FontStyles.Bold);
        Place(missionHeader.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, top - 85f), new Vector2(1400f, 50f));
        missionHeader.characterSpacing = 18f;
        missionHeader.text = missionTitle;

        for (int i = 0; i < missionLines.Length; i++)
        {
            TextMeshProUGUI item = NewText("Mission Item " + i, prt, 46f, TextAlignmentOptions.Center, Color.white, FontStyles.Normal);
            Place(item.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, top - 170f - i * 90f), new Vector2(1600f, 70f));
            item.text = "<color=#FF5C42>•</color>  " + missionLines[i];
            missionItems.Add(item);
        }

        missionFooterText = NewText("Mission Footer", prt, 30f, TextAlignmentOptions.Center, new Color(0.78f, 0.8f, 0.85f), FontStyles.Italic);
        Place(missionFooterText.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, -top + 55f), new Vector2(1400f, 50f));
        missionFooterText.text = missionFooter;
        missionGroup.alpha = 0f;

        flash = NewImage("Flash", t, new Color(1f, 1f, 1f, 0f));
        Stretch(flash.rectTransform);

        // Barras de cinema.
        barTop = NewImage("Letterbox Top", t, Color.black).rectTransform;
        barTop.anchorMin = new Vector2(0f, 1f);
        barTop.anchorMax = new Vector2(1f, 1f);
        barTop.pivot = new Vector2(0.5f, 1f);
        barTop.sizeDelta = Vector2.zero;
        barBottom = NewImage("Letterbox Bottom", t, Color.black).rectTransform;
        barBottom.anchorMin = new Vector2(0f, 0f);
        barBottom.anchorMax = new Vector2(1f, 0f);
        barBottom.pivot = new Vector2(0.5f, 0f);
        barBottom.sizeDelta = Vector2.zero;

        // Legenda dentro da barra de baixo.
        subtitle = NewText("Subtitle", t, 34f, TextAlignmentOptions.Center, new Color(0.93f, 0.93f, 0.93f), FontStyles.Normal);
        RectTransform srt = subtitle.rectTransform;
        srt.anchorMin = new Vector2(0f, 0f);
        srt.anchorMax = new Vector2(1f, 0f);
        srt.pivot = new Vector2(0.5f, 0f);
        srt.sizeDelta = new Vector2(-420f, BarHeight);
        srt.anchoredPosition = Vector2.zero;
        subtitle.alpha = 0f;

        skipHint = NewText("Skip Hint", t, 20f, TextAlignmentOptions.Right, new Color(0.75f, 0.75f, 0.75f), FontStyles.Normal);
        RectTransform krt = skipHint.rectTransform;
        krt.anchorMin = krt.anchorMax = krt.pivot = new Vector2(1f, 0f);
        krt.sizeDelta = new Vector2(400f, 40f);
        krt.anchoredPosition = new Vector2(-40f, 38f);
        skipHint.characterSpacing = 6f;
        skipHint.text = skipText;
        skipHint.alpha = 0f;

        fade = NewImage("Fade", t, Color.black);
        Stretch(fade.rectTransform);

        // Cartão de alerta (aparece por cima do preto).
        alertText = NewText("Alert", t, 92f, TextAlignmentOptions.Center, new Color(1f, 0.16f, 0.12f), FontStyles.Bold);
        Place(alertText.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, 40f), new Vector2(1800f, 140f));
        alertText.characterSpacing = 20f;
        alertSub = NewText("Alert Sub", t, 32f, TextAlignmentOptions.Center, Color.white, FontStyles.Normal);
        Place(alertSub.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, -55f), new Vector2(1600f, 60f));
        alertSub.characterSpacing = 12f;
        alertText.alpha = alertSub.alpha = 0f;
    }

    private IEnumerator AlertCard(float duration)
    {
        alertText.text = alertTitle;
        alertSub.text = alertSubtitle;
        alertSub.maxVisibleCharacters = 0;
        float t = 0f;
        while (t < duration)
        {
            float blink = 0.5f - 0.5f * Mathf.Cos(t * Mathf.PI * 2f);
            float inA = Mathf.Clamp01(t / 0.35f);
            float outA = Mathf.Clamp01((duration - t) / 0.5f);
            alertText.alpha = Mathf.Lerp(1f, 0.3f, blink) * inA * outA;
            alertSub.maxVisibleCharacters = Mathf.FloorToInt(Mathf.Max(0f, t - 0.6f) * 32f);
            alertSub.alpha = outA;
            t += Time.deltaTime;
            yield return null;
        }
        alertText.alpha = alertSub.alpha = 0f;
    }

    private void ShowSubtitle(string text, float duration)
    {
        if (subtitleRoutine != null) StopCoroutine(subtitleRoutine);
        subtitleRoutine = StartCoroutine(SubtitleRoutine(text, duration));
    }

    private IEnumerator SubtitleRoutine(string text, float duration)
    {
        subtitle.text = text;
        subtitle.maxVisibleCharacters = 0;
        subtitle.alpha = 1f;
        float t = 0f;
        while (t < duration)
        {
            subtitle.maxVisibleCharacters = Mathf.FloorToInt(t * 40f);
            subtitle.alpha = Mathf.Clamp01((duration - t) / 0.4f);
            t += Time.deltaTime;
            yield return null;
        }
        subtitle.alpha = 0f;
    }

    private IEnumerator TitleCard(float duration)
    {
        titleSmall.text = bossSubtitle;
        titleBig.text = bossTitle;
        float t = 0f;
        while (t < duration)
        {
            float outA = Mathf.Clamp01((duration - t) / 0.6f);
            titleBig.alpha = Ease(Mathf.Clamp01(t / 0.5f)) * outA;
            titleBig.characterSpacing = Mathf.Lerp(40f, 6f, Ease(Mathf.Clamp01(t / 2.4f)));
            titleSmall.alpha = Ease(Mathf.Clamp01((t - 0.4f) / 0.8f)) * outA;
            t += Time.deltaTime;
            yield return null;
        }
        titleBig.alpha = titleSmall.alpha = 0f;
    }

    private IEnumerator Mission(float duration)
    {
        float t = 0f;
        while (t < duration)
        {
            float outA = Mathf.Clamp01((duration - t) / 0.8f);
            missionGroup.alpha = Ease(Mathf.Clamp01(t / 0.8f)) * outA;
            missionHeader.characterSpacing = Mathf.Lerp(30f, 18f, Ease(Mathf.Clamp01(t / 1.5f)));
            for (int i = 0; i < missionItems.Count; i++)
            {
                float k = Ease(Mathf.Clamp01((t - 0.7f - i * 0.75f) / 0.6f));
                missionItems[i].alpha = k;
                RectTransform rt = missionItems[i].rectTransform;
                rt.anchoredPosition = new Vector2(Mathf.Lerp(-40f, 0f, k), rt.anchoredPosition.y);
            }
            missionFooterText.alpha = Ease(Mathf.Clamp01((t - 0.9f - missionItems.Count * 0.75f) / 0.8f));
            t += Time.deltaTime;
            yield return null;
        }
        missionGroup.alpha = 0f;
    }

    private IEnumerator Bars(bool show, float duration)
    {
        float from = barTop.sizeDelta.y, to = show ? BarHeight : 0f;
        yield return Tween(from, to, duration, h =>
        {
            barTop.sizeDelta = new Vector2(0f, h);
            barBottom.sizeDelta = new Vector2(0f, h);
        });
    }

    private static RectTransform NewRect(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return (RectTransform)go.transform;
    }

    private static Image NewImage(string name, Transform parent, Color color)
    {
        RectTransform rt = NewRect(name, parent);
        var img = rt.gameObject.AddComponent<Image>();
        img.color = color;
        img.raycastTarget = false;
        return img;
    }

    private static TextMeshProUGUI NewText(string name, Transform parent, float size, TextAlignmentOptions align, Color color, FontStyles style)
    {
        RectTransform rt = NewRect(name, parent);
        var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
        if (TMP_Settings.defaultFontAsset != null) t.font = TMP_Settings.defaultFontAsset;
        t.fontSize = size;
        t.alignment = align;
        t.color = color;
        t.fontStyle = style;
        t.raycastTarget = false;
        t.enableWordWrapping = true;
        t.richText = true;
        t.text = string.Empty;
        return t;
    }

    private static void Place(RectTransform rt, Vector2 anchor, Vector2 pos, Vector2 size)
    {
        rt.anchorMin = rt.anchorMax = anchor;
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = pos;
        rt.sizeDelta = size;
    }

    private static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
    }

    private static void SetAlpha(Graphic g, float a)
    {
        Color c = g.color;
        c.a = a;
        g.color = c;
    }

    // ───────────────────────────────────────────────────────────── áudio

    private void PlayOneShot(AudioClip clip, float volume, float pitch)
    {
        if (clip == null) return;
        var go = new GameObject("SFX " + clip.name);
        go.transform.SetParent(transform, false);
        var src = go.AddComponent<AudioSource>();
        src.spatialBlend = 0f;
        src.playOnAwake = false;
        src.clip = clip;
        src.volume = volume;
        src.pitch = pitch;
        src.Play();
        Destroy(go, clip.length / Mathf.Max(0.1f, pitch) + 0.2f);
    }

    private IEnumerator FadeAudio(AudioSource src, float to, float duration)
    {
        if (src == null) yield break;
        float from = src.volume;
        yield return Tween(from, to, duration, v => src.volume = v);
        if (to <= 0f) src.Stop();
    }

    private const int SampleRate = 44100;

    /// <summary>Sirene de alerta de duas notas, gerada por código.</summary>
    private static AudioClip MakeSiren()
    {
        const float length = 32f;
        int n = (int)(SampleRate * length);
        var data = new float[n];
        double phase = 0;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)SampleRate;
            float lfo = 0.5f - 0.5f * Mathf.Cos(t * Mathf.PI); // período 2 s
            float f = Mathf.Lerp(360f, 520f, lfo);               // mais grave, menos estridente
            phase += 2.0 * Math.PI * f / SampleRate;
            // Seno puro (sem distorção) + um harmônico bem fraco: som de alarme distante.
            float s = (float)Math.Sin(phase) * 0.85f + (float)Math.Sin(phase * 2.0) * 0.05f;
            float swell = Mathf.Lerp(0.35f, 1f, lfo);            // o volume sobe e desce junto com a nota
            float env = Mathf.Clamp01(t / 1.5f) * Mathf.Clamp01((length - t) / 1f);
            data[i] = s * swell * env * 0.5f;
        }
        var clip = AudioClip.Create("Siren", n, 1, SampleRate, false);
        clip.SetData(data, 0);
        return clip;
    }

    /// <summary>Impacto grave (queda do boss), gerado por código.</summary>
    private static AudioClip MakeBoom()
    {
        const float length = 2.4f;
        int n = (int)(SampleRate * length);
        var data = new float[n];
        var rng = new System.Random(7);
        double phase = 0;
        float lp = 0f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)SampleRate;
            float f = 28f + 75f * Mathf.Exp(-t * 6f);
            phase += 2.0 * Math.PI * f / SampleRate;
            float body = (float)Math.Sin(phase) * Mathf.Exp(-t * 2.2f);
            lp += ((float)rng.NextDouble() * 2f - 1f - lp) * 0.07f;
            float noise = lp * Mathf.Exp(-t * 7f) * 2.2f;
            float attack = Mathf.Clamp01(t / 0.004f);
            data[i] = (float)Math.Tanh((body + noise) * 1.8f) * 0.85f * attack;
        }
        var clip = AudioClip.Create("Boom", n, 1, SampleRate, false);
        clip.SetData(data, 0);
        return clip;
    }

    /// <summary>Drone grave de tensão para a entrada do boss.</summary>
    private static AudioClip MakeDrone()
    {
        const float length = 7f;
        int n = (int)(SampleRate * length);
        var data = new float[n];
        double p1 = 0, p2 = 0;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)SampleRate;
            p1 += 2.0 * Math.PI * 41.2 / SampleRate;
            p2 += 2.0 * Math.PI * 61.9 / SampleRate;
            float s = 0f;
            for (int k = 1; k <= 7; k++)
            {
                s += (float)(Math.Sin(p1 * k) + 0.6 * Math.Sin(p2 * k)) / k;
            }
            float trem = 0.8f + 0.2f * Mathf.Sin(t * 2f * Mathf.PI * 0.7f);
            float env = Mathf.Clamp01(t / 1.2f) * Mathf.Clamp01((length - t) / 2.5f);
            data[i] = (float)Math.Tanh(s * 0.45f) * env * trem * 0.55f;
        }
        var clip = AudioClip.Create("Drone", n, 1, SampleRate, false);
        clip.SetData(data, 0);
        return clip;
    }

    // ───────────────────────────────────────────────────────────── utilidades

    private IEnumerator Tween(float from, float to, float duration, Action<float> set)
    {
        float t = 0f;
        while (t < duration)
        {
            set(Mathf.Lerp(from, to, Ease(t / duration)));
            t += Time.deltaTime;
            yield return null;
        }
        set(to);
    }

    private static float Ease(float t)
    {
        t = Mathf.Clamp01(t);
        return Mathf.Lerp(t, t * t * (3f - 2f * t), 0.65f);
    }

    private static Vector3 Dir(float yaw) => Quaternion.Euler(0f, yaw, 0f) * Vector3.forward;

    private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

    private static float YawOf(Vector3 v) => Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;

    private static float YawTowards(Vector3 from, Vector3 to) => YawOf(Flat(to - from));

    private static float PathLength(NavMeshPath path)
    {
        float len = 0f;
        for (int i = 1; i < path.corners.Length; i++) len += Vector3.Distance(path.corners[i - 1], path.corners[i]);
        return len;
    }
}
