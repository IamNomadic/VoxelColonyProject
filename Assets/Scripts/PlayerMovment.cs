using UnityEngine;

[RequireComponent(typeof(CharacterController), typeof(Rigidbody))]
public class PlayerMovement : MonoBehaviour
{
    [Header("External Camera")]
    public Transform externalCamera;
    public Vector3 cameraLocalOffset = new Vector3(0f, 1.6f, 0f);

    [Header("Survival Movement Settings")]
    public float moveSpeed = 6f;
    public float sprintMultiplier = 1.5f;
    [Min(0.01f)] public float walkAcceleration = 36f;
    [Min(0.01f)] public float walkDeceleration = 30f;

    [Header("Simulation Integration")]
    public bool obeysSimulationClock = false; // NEW: Determines if we use real-time or sim-time

    [Header("Survival Settings (Gravity)")]
    public float jumpSpeed = 8f;
    public float gravity = -20f;

    [Header("Creative Settings (Flight)")]
    [Tooltip("Horizontal movement speed in commander, builder, and scanner modes.")]
    public float flyMoveSpeed = 6f;
    public float flySprintMultiplier = 1.5f;
    public float verticalFlySpeed = 8f;

    [Header("Look Settings")]
    public float mouseSensitivity = 4f;
    public bool invertY = false;
    public float minPitch = -89f;
    public float maxPitch = 89f;

    [Header("Physics")]
    public float playerRadius = 1f;
    public LayerMask collisionMask;

    [Header("Player Light Aura")]
    [Min(0f)] public float auraRange = 5f;
    [Range(0f, 1f)] public float auraBrightness = 0.35f;
    public Color auraColor = new Color(1f, 0.92f, 0.8f);

    // State
    public bool isFlying { get; private set; }
    private Rigidbody rb;
    private CharacterController charCtrl;
    private GameModeController gameMode;
    private float yaw;
    private float pitch;
    private Vector3 desiredVelocity;
    private Vector3 walkVelocity;
    private float verticalVelocity = 0f;
    private Light auraLight;

    public bool InputLocked { get; set; } = false;
    internal bool TextInputFocused { get; set; }
    internal bool AutomaticMouseLook { get; set; } = true;
    internal VoxelWorld CommanderFlightWorld { get; set; }
    internal Vector3 CameraPosition => transform.position + CameraOffset;
    private Vector3 CameraOffset => Quaternion.Euler(0f, yaw, 0f) * cameraLocalOffset;

    void Awake()
    {
        var auraObject = new GameObject("Player Light Aura");
        auraObject.transform.SetParent(transform, false);
        auraLight = auraObject.AddComponent<Light>();
        auraLight.type = LightType.Point;
        auraLight.shadows = LightShadows.None;
        gameMode = GetComponent<GameModeController>();
        if (externalCamera == null && Camera.main != null) externalCamera = Camera.main.transform;

        if (externalCamera != null)
        {
            Camera cam = externalCamera.GetComponent<Camera>();
            if (cam != null) cam.nearClipPlane = 0.01f;
        }

        rb = GetComponent<Rigidbody>();
        rb.useGravity = false;
        rb.isKinematic = true;
        rb.interpolation = RigidbodyInterpolation.Interpolate;

        charCtrl = GetComponent<CharacterController>();
        charCtrl.radius = playerRadius;
        charCtrl.height = 1.65f;
        charCtrl.center = new Vector3(0, 0.5f, 0);
        charCtrl.stepOffset = 0.2f;

        if (collisionMask == 0) collisionMask = -1;

        yaw = transform.eulerAngles.y;
        if (externalCamera != null)
        {
            float camPitch = externalCamera.eulerAngles.x;
            pitch = camPitch > 180f ? camPitch - 360f : camPitch;
        }
    }

    public void SetFlying(bool state)
    {
        isFlying = state;
        if (charCtrl != null) charCtrl.enabled = !isFlying;
        walkVelocity = Vector3.zero;
        verticalVelocity = 0f;
    }

    public void Teleport(Vector3 position)
    {
        transform.position = position;
        rb.position = position;
        desiredVelocity = Vector3.zero;
        walkVelocity = Vector3.zero;
        verticalVelocity = 0f;
        Physics.SyncTransforms();
    }

    public void RestoreLook(Quaternion rotation)
    {
        var angles = rotation.eulerAngles;
        yaw = angles.y;
        pitch = angles.x > 180f ? angles.x - 360f : angles.x;
        if (externalCamera != null) externalCamera.rotation = rotation;
        if (!isFlying) transform.rotation = Quaternion.Euler(0f, yaw, 0f);
    }

    internal void FocusCamera(Vector3 position, Quaternion rotation)
    {
        RestoreLook(rotation);
        Teleport(position - CameraOffset);
        if (externalCamera != null) externalCamera.position = position;
    }

    void Update()
    {
        if (CommandConsole.IsOpen)
        {
            walkVelocity = Vector3.zero;
            return;
        }
        if (InputLocked || TextInputFocused)
        {
            desiredVelocity = Vector3.zero;
            walkVelocity = Vector3.zero;
            return;
        }

        if (AutomaticMouseLook) HandleLook();

        if (isFlying) HandleFlyMove();
        else HandleWalkMove();
    }

    internal void HandleLook()
    {
        float mx = Input.GetAxis("Mouse X");
        float my = Input.GetAxis("Mouse Y") * (invertY ? 1f : -1f);

        yaw += mx * mouseSensitivity;
        pitch += my * mouseSensitivity;
        pitch = Mathf.Clamp(pitch, minPitch, maxPitch);

        Quaternion rigRot = Quaternion.Euler(0f, yaw, 0f);
        if (externalCamera != null) externalCamera.rotation = rigRot * Quaternion.Euler(pitch, 0f, 0f);
        if (!isFlying) transform.rotation = rigRot;
    }

    void HandleFlyMove()
    {
        float forwardInput = Input.GetAxisRaw("Vertical");
        float strafeInput = Input.GetAxisRaw("Horizontal");
        float up = (Input.GetKey(KeyCode.Space) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftControl) ? 1f : 0f);

        float currentSpeed = Input.GetKey(KeyCode.LeftShift) ? flyMoveSpeed * flySprintMultiplier : flyMoveSpeed;

        Vector3 camForward = externalCamera.forward;
        Vector3 camRight = externalCamera.right;
        camForward.y = 0f; camRight.y = 0f;
        camForward.Normalize(); camRight.Normalize();

        Vector3 horizontal = (camForward * forwardInput + camRight * strafeInput).normalized;
        desiredVelocity = (horizontal * currentSpeed) + (Vector3.up * (up * verticalFlySpeed));
    }

    void HandleWalkMove()
    {
        // Use Simulation Clock if active, otherwise use Unity real-time
        float dt = (obeysSimulationClock && SimulationClock.Instance != null)
            ? SimulationClock.Instance.SimulationDeltaTime
            : Time.deltaTime;
        if (dt <= 0f) return;

        float forwardInput = Input.GetAxisRaw("Vertical");
        float strafeInput = Input.GetAxisRaw("Horizontal");

        float currentSpeed = Input.GetKey(KeyCode.LeftShift) ? moveSpeed * sprintMultiplier : moveSpeed;

        Vector3 camForward = externalCamera.forward;
        Vector3 camRight = externalCamera.right;
        camForward.y = 0f; camRight.y = 0f;
        camForward.Normalize(); camRight.Normalize();

        Vector3 targetVelocity = (camForward * forwardInput + camRight * strafeInput).normalized * currentSpeed;
        float rate = targetVelocity == Vector3.zero || targetVelocity.sqrMagnitude < walkVelocity.sqrMagnitude
            ? walkDeceleration
            : walkAcceleration;
        walkVelocity = Vector3.MoveTowards(walkVelocity, targetVelocity, rate * dt);

        if (charCtrl.isGrounded)
        {
            verticalVelocity = -2f;
            if (Input.GetKeyDown(KeyCode.Space)) verticalVelocity = jumpSpeed;
        }
        else
        {
            verticalVelocity += gravity * dt;
        }

        if (charCtrl.enabled)
        {
            Vector3 before = transform.position;
            MoveWalking((walkVelocity + Vector3.up * verticalVelocity) * dt);
            Vector3 delta = transform.position - before;
            PawnSpawner.Instance?.RecordWalkingDistance(new Vector2(delta.x, delta.z).magnitude);
        }

        rb.position = transform.position;
    }

    private void MoveWalking(Vector3 displacement)
    {
        Pawn pawn = gameMode != null ? gameMode.PossessedPawn : null;
        if (pawn == null || !pawn.HasAllowedZones)
        {
            charCtrl.Move(displacement);
            return;
        }

        int steps = Mathf.Max(1, Mathf.CeilToInt(new Vector2(displacement.x, displacement.z).magnitude / 0.45f));
        Vector3 step = displacement / steps;
        for (int i = 0; i < steps; i++)
        {
            Vector3 start = transform.position;
            bool inside = pawn.DistanceToAllowedArea(Vector3Int.FloorToInt(start)) == 0;
            Vector3 move = step;
            if (inside && pawn.DistanceToAllowedArea(Vector3Int.FloorToInt(start + move)) > 0)
                move = Vector3.up * step.y;
            charCtrl.Move(move);
            // Collision sliding can change the endpoint even when the requested move stays inside.
            Vector3 end = transform.position;
            if (inside && pawn.DistanceToAllowedArea(Vector3Int.FloorToInt(end)) > 0)
            {
                charCtrl.enabled = false;
                transform.position = new Vector3(start.x, end.y, start.z);
                charCtrl.enabled = true;
            }
        }
    }

    void FixedUpdate()
    {
        if (isFlying)
        {
            Vector3 displacement = desiredVelocity * Time.fixedDeltaTime;
            Vector3 finalPos = rb.position;

            if (displacement.magnitude > 0.001f)
            {
                if (Physics.SphereCast(rb.position, playerRadius, displacement.normalized, out RaycastHit hit, displacement.magnitude, collisionMask))
                    finalPos = rb.position + (displacement.normalized * Mathf.Max(0, hit.distance - 0.01f));
                else
                    finalPos = rb.position + displacement;
            }

            if (CommanderFlightWorld != null && finalPos != rb.position)
            {
                Vector3 offset = CameraOffset;
                finalPos = CommanderFlightWorld.ClipCameraMove(rb.position + offset, finalPos + offset) - offset;
            }
            rb.MovePosition(finalPos);
            rb.MoveRotation(Quaternion.Euler(0f, yaw, 0f));
        }
    }

    void LateUpdate()
    {
        if (externalCamera != null) externalCamera.position = CameraPosition;
        UpdateAura();
    }

    private void UpdateAura()
    {
        Vector3 position = CameraPosition;
        float range = Mathf.Max(0f, auraRange);
        float brightness = Mathf.Clamp01(auraBrightness);
        auraLight.transform.position = position;
        auraLight.range = range;
        auraLight.intensity = brightness;
        auraLight.color = auraColor;
        auraLight.enabled = range > 0f && brightness > 0f;
        Shader.SetGlobalVector("_PlayerAura", new Vector4(position.x, position.y, position.z, range));
        Shader.SetGlobalFloat("_PlayerAuraBrightness", brightness);
    }

    void OnDisable()
    {
        if (auraLight != null) auraLight.enabled = false;
        Shader.SetGlobalFloat("_PlayerAuraBrightness", 0f);
    }
}