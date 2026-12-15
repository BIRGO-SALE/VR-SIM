using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using GorillaLocomotion;
using UnityEngine;
using UnityEngine.InputSystem;

namespace VRSimulator
{
    [BepInPlugin("com.wookw.vrsimulator", "VR Simulator", "1.14.2")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ConfigEntry<bool> RecordKeysEnabled;
        internal static ConfigEntry<Key> ToggleKey;
        internal static ConfigEntry<float> HandSpeed, HandSmoothing;

        void Awake()
        {
            RecordKeysEnabled = Config.Bind("Controls", "EnableRecordKeys", true,
                "Set to false so F1-F10 and Ctrl+1-9 can't record over your saved clips.");
            ToggleKey = Config.Bind("Controls", "ToggleKey", Key.T,
                "Key that turns the VR simulator on and off.");

            // Own object: Gorilla Tag can destroy BepInEx's manager object.
            HandSpeed = Config.Bind("Hands", "Sensitivity", 1f,
                "Mouse sensitivity for Q/E hands. Lower is slower.");
            HandSmoothing = Config.Bind("Hands", "Smoothing", 0.12f,
                "Seconds the Q/E hands take to catch up with the mouse.");

            var go = new GameObject("VRSimulator") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<Simulator>();
        }
    }

    struct Frame
    {
        public float T;
        public Vector3[] P;      // head, left, right
        public Quaternion[] R;
    }

    // Runs before the game's locomotion LateUpdate so it sees the replayed hands.
    [DefaultExecutionOrder(-30000)]
    public class Simulator : MonoBehaviour
    {
        const float RecordSeconds = 5f, Countdown = 3f;
        const float Blend = 0.45f;              // animation switch smoothing (seconds)
        const float SprintRate = 1.5f;          // playback speed when no sprint clip exists
        const float MouseSensitivity = 0.12f;
        const float FlySpeed = 7f, FlyFastSpeed = 15f;
        const float JumpRaiseSeconds = 0.2f, JumpArmLift = 0.35f;
        const float HeadSway = 0.35f;           // how much recorded head motion is kept (0-1)
        static readonly string[] Names = { "idle", "forward", "back", "left", "right", "sprint", "jump",
                                           "sprint_back", "sprint_left", "sprint_right" };

        readonly Dictionary<string, List<Frame>> clips = new Dictionary<string, List<Frame>>();
        // Every take of each movement; clips[name] holds the one playing now.
        readonly Dictionary<string, List<List<Frame>>> takes = new Dictionary<string, List<List<Frame>>>();
        readonly Dictionary<List<Frame>, string> files = new Dictionary<List<Frame>, string>();
        string playingFile;      // shown under the status text
        // Q / E held-up hands. Offsets are from the eyes, in view space.
        static readonly Vector3 RestLeft = new Vector3(-0.25f, -0.15f, 0.45f);
        static readonly Vector3 RestRight = new Vector3(0.25f, -0.15f, 0.45f);
        const float HandSensitivity = 0.0008f, ReachStep = 0.05f, RaiseSeconds = 0.3f;
        bool raiseLeft, raiseRight;
        float leftWeight, rightWeight;
        Vector3 leftOffset = RestLeft, rightOffset = RestRight;   // where the mouse wants them
        Vector3 leftShown = RestLeft, rightShown = RestRight;     // smoothed
        Vector3 leftVelocity, rightVelocity;
        Quaternion leftPalm, rightPalm;
        readonly Transform[] parts = new Transform[3];
        readonly List<Behaviour> disabled = new List<Behaviour>();

        bool playing, flying, looking, thirdWasActive;
        float pitch, rate = 1f;
        Frame shown;             // current animation pose, without mouse look
        readonly Vector3[] offP = new Vector3[3];
        readonly Quaternion[] offR = new Quaternion[3];
        string current, recording, status = "";
        float clipTime, blendTime, recordStart;
        List<Frame> buffer;

        string Folder => Path.Combine(Paths.ConfigPath, "VRSimulator");

        void Start()
        {
            view = gameObject.AddComponent<ViewCamera>();
            Directory.CreateDirectory(Folder);
            foreach (var n in Names) LoadTakes(n);
            for (int i = 1; i <= 9; i++)
            {
                var frames = Load("emote" + i);
                if (frames != null) { clips["emote" + i] = frames; files[frames] = "emote" + i; }
            }
        }

        bool FindParts()
        {
            if (parts[0] && parts[1] && parts[2]) return true;
            if (GTPlayer.Instance == null) return false;
            var root = GTPlayer.Instance.transform;
            parts[0] = root.Find("TurnParent/Main Camera");
            parts[1] = root.Find("TurnParent/LeftHand Controller");
            parts[2] = root.Find("TurnParent/RightHand Controller");
            return parts[0] && parts[1] && parts[2];
        }

        // Offline, private rooms and modded lobbies only. Never public lobbies.
        static bool Allowed()
        {
            var net = NetworkSystem.Instance;
            if (net == null || !net.InRoom) return true;
            return net.SessionIsPrivate || (net.GameModeString ?? "").Contains("Casual");
        }

        void LateUpdate()
        {
            var kb = Keyboard.current;
            if (kb == null || !FindParts()) return;

            if (recording != null) { Record(); return; }

            bool ctrl = kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed;
            int digit = 0;
            for (int i = 1; i <= 9; i++)
                if (kb[(Key)((int)Key.Digit1 + i - 1)].wasPressedThisFrame) digit = i;

            if (digit > 0 && ctrl && Plugin.RecordKeysEnabled.Value)
            {
                SetPlaying(false);
                recording = "emote" + digit;
                recordStart = Time.unscaledTime + Countdown;
                buffer = new List<Frame>();
                return;
            }

            var keys = new[] { kb.f1Key, kb.f2Key, kb.f3Key, kb.f4Key, kb.f5Key, kb.f6Key, kb.f7Key, kb.f8Key, kb.f9Key, kb.f10Key };
            for (int i = 0; Plugin.RecordKeysEnabled.Value && i < keys.Length; i++)
            {
                if (!keys[i].wasPressedThisFrame) continue;
                SetPlaying(false);
                recording = Names[i];
                recordStart = Time.unscaledTime + Countdown;
                buffer = new List<Frame>();
                return;
            }

            var toggle = Plugin.ToggleKey.Value;
            if (toggle != Key.None && kb[toggle].wasPressedThisFrame) SetPlaying(!playing);
            if (kb.xKey.wasPressedThisFrame)
            {
                if (!playing) SetPlaying(true);
                flying = !flying;
            }
            if (!playing) return;
            if (!Allowed()) { SetPlaying(true); status = "Off: public lobby"; return; }

            SelectHands();
            raiseLeft = kb.qKey.isPressed;
            raiseRight = kb.eKey.isPressed;
            if (raiseLeft && leftWeight <= 0) leftPalm = PalmOut(true);
            if (raiseRight && rightWeight <= 0) rightPalm = PalmOut(false);
            Look(kb);
            // V cycles: first person -> third person -> shoulder
            if (kb.vKey.wasPressedThisFrame) { view.Mode = (view.Mode + 1) % 3; ShowView(); }

            bool sprint = kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed;
            string want = kb.wKey.isPressed ? "forward" : kb.sKey.isPressed ? "back"
                        : kb.aKey.isPressed ? "left" : kb.dKey.isPressed ? "right" : "idle";
            float targetRate = 1f;

            if (digit > 0 && !ctrl) StartEmote("emote" + digit);
            if (want != "idle" && emote != "jump") emote = null; // moving cancels an emote

            bool jumping = !flying && kb.spaceKey.isPressed;
            if (jumping && kb.spaceKey.wasPressedThisFrame && clips.ContainsKey("jump"))
            {
                emote = "jump";
                current = null;
            }
            if (!jumping && emote == "jump") emote = null;
            jumpLift = Mathf.MoveTowards(jumpLift, jumping ? JumpArmLift : 0,
                                         JumpArmLift / JumpRaiseSeconds * Time.deltaTime);
            // Emotes play once, then return to idle.
            if (emote != null && emote != "jump" && current == emote && clips.TryGetValue(emote, out var playingClip)
                && clipTime + Time.deltaTime >= playingClip[playingClip.Count - 1].T) emote = null;
            if (emote == "emote1" && !clips.ContainsKey("emote1") && current == emote
                && clipTime + Time.deltaTime >= armsOut[armsOut.Count - 1].T) emote = null;

            if (emote != null) want = emote;
            else if (flying) want = "idle";
            else if (sprint && want != "idle")
            {
                var running = want == "forward" ? "sprint" : "sprint_" + want;
                if (clips.ContainsKey(running)) want = running;
                else targetRate = SprintRate;
            }
            rate = Mathf.MoveTowards(rate, targetRate, 2f * Time.deltaTime);

            Play(want);
            if (flying) status = "FLY (X to land)";
            Apply();
        }

        void Look(Keyboard kb)
        {
            float yaw = 0;

            var mouse = Mouse.current;
            // In hand mode the right button is grip, so the mouse looks around freely.
            bool raising = raiseLeft || raiseRight;
            bool hold = mouse != null && (raising || useLeft || useRight || mouse.rightButton.isPressed);
            if (hold != looking)
            {
                looking = hold;
                Cursor.lockState = hold ? CursorLockMode.Locked : CursorLockMode.None;
                Cursor.visible = !hold;
            }
            if (raising && mouse != null)
            {
                MoveHands(mouse);
            }
            else if (hold)
            {
                var delta = mouse.delta.ReadValue() * MouseSensitivity;
                yaw += delta.x;
                pitch = Mathf.Clamp(pitch - delta.y, -80f, 80f);
            }

            if (yaw != 0) GTPlayer.Instance.Turn(yaw);
        }

        void MoveHands(Mouse mouse)
        {
            var move = mouse.delta.ReadValue() * (HandSensitivity * Plugin.HandSpeed.Value);
            float scroll = mouse.scroll.ReadValue().y;
            var step = new Vector3(move.x, move.y, scroll == 0 ? 0 : Mathf.Sign(scroll) * ReachStep);
            if (raiseLeft) leftOffset = Reach(leftOffset + step);
            if (raiseRight) rightOffset = Reach(rightOffset + step);
        }

        static Vector3 Reach(Vector3 v) => new Vector3(Mathf.Clamp(v.x, -0.8f, 0.8f),
                                                       Mathf.Clamp(v.y, -0.7f, 0.7f),
                                                       Mathf.Clamp(v.z, 0.15f, 0.9f));

        // Blends one hand from the animation up to where the mouse is holding it.
        void RaiseHand(int part, bool raised, ref float weight, ref Vector3 offset, Vector3 rest,
                       ref Vector3 smoothed, ref Vector3 velocity, Quaternion palm)
        {
            weight = Mathf.MoveTowards(weight, raised ? 1 : 0, Time.deltaTime / RaiseSeconds);
            if (weight <= 0)
            {
                offset = smoothed = rest; // next time it starts from the resting spot
                velocity = Vector3.zero;
                return;
            }
            smoothed = Vector3.SmoothDamp(smoothed, offset, ref velocity,
                                          Mathf.Max(0.001f, Plugin.HandSmoothing.Value));
            var view = Quaternion.Euler(pitch, 0, 0);
            float w = Mathf.SmoothStep(0, 1, weight);
            var target = parts[0].localPosition + view * smoothed * neckScale;
            parts[part].localPosition = Vector3.Lerp(parts[part].localPosition, target, w);
            parts[part].localRotation = Quaternion.Slerp(parts[part].localRotation, view * palm, w);
        }

        void SelectHands()
        {
            var mouse = Mouse.current;
            if (mouse == null) return;
            if (!fingersHooked && ControllerInputPoller.instance != null)
            {
                ControllerInputPoller.AddUpdateCallback(DriveFingers); // added once, stays
                fingersHooked = true;
            }
            if (mouse.forwardButton.wasPressedThisFrame) useLeft = true;    // mouse 5
            if (mouse.backButton.wasPressedThisFrame) useRight = true;      // mouse 4
            if (mouse.middleButton.wasPressedThisFrame) ReleaseHands();     // wheel click
        }

        void ReleaseHands()
        {
            // Open any hand we were holding closed before letting go of control.
            var input = ControllerInputPoller.instance;
            if (input != null)
            {
                if (useLeft) SetHand(input, true, false, false, false, ref leftGripped);
                if (useRight) SetHand(input, false, false, false, false, ref rightGripped);
            }
            useLeft = useRight = false;
        }

        // Runs right after the game has read the (missing) controllers each frame.
        void DriveFingers()
        {
            var input = ControllerInputPoller.instance;
            var mouse = Mouse.current;
            if (input == null || mouse == null) return;

            bool first = mouse.leftButton.isPressed, second = mouse.rightButton.isPressed;
            if (useLeft || raiseLeft) SetHand(input, true, first, second, first && second, ref leftGripped);
            else if (leftGripped) SetHand(input, true, false, false, false, ref leftGripped);
            if (useRight || raiseRight) SetHand(input, false, first, second, first && second, ref rightGripped);
            else if (rightGripped) SetHand(input, false, false, false, false, ref rightGripped);
        }

        static void SetHand(ControllerInputPoller input, bool isLeft, bool index, bool grip,
                            bool thumb, ref bool wasGripped)
        {
            if (isLeft)
            {
                input.leftControllerIndexFloat = index ? 1 : 0;
                input.leftControllerGripFloat = grip ? 1 : 0;
                input.leftControllerPrimaryButtonTouch = thumb;
                input.leftControllerPrimaryButton = thumb;
                input.leftGrab = grip;
                input.leftGrabRelease = !grip;
                input.leftGrabMomentary = grip && !wasGripped;
                input.leftGrabReleaseMomentary = !grip && wasGripped;
            }
            else
            {
                input.rightControllerIndexFloat = index ? 1 : 0;
                input.rightControllerGripFloat = grip ? 1 : 0;
                input.rightControllerPrimaryButtonTouch = thumb;
                input.rightControllerPrimaryButton = thumb;
                input.rightGrab = grip;
                input.rightGrabRelease = !grip;
                input.rightGrabMomentary = grip && !wasGripped;
                input.rightGrabReleaseMomentary = !grip && wasGripped;
            }
            wasGripped = grip;
        }

        void Play(string name)
        {
            if (name != current) PickTake(name);
            if (!clips.TryGetValue(name, out var clip) && name == "emote1") clip = armsOut;
            if (clip == null)
            {
                status = "No '" + name + "' clip recorded";
                playingFile = null;
                return;
            }

            bool changed = name != current;
            float length = clip[clip.Count - 1].T;
            if (changed)
            {
                current = name;
                clipTime = 0;
            }
            else
            {
                clipTime += Time.deltaTime * rate;
                if (clipTime > length)
                {
                    clipTime -= length;
                    PickTake(name);
                    clip = clips[name];
                    clipTime %= clip[clip.Count - 1].T;
                    changed = true; // smooth the loop seam too
                }
            }

            var s = Sample(clip, clipTime);
            if (changed)
            {
                // Remember the gap to the old pose and fade it out while the new clip plays.
                for (int i = 0; i < 3; i++)
                {
                    offP[i] = shown.P[i] - s.P[i];
                    offR[i] = shown.R[i] * Quaternion.Inverse(s.R[i]);
                }
                blendTime = 0;
            }
            else blendTime += Time.deltaTime;

            float w = Mathf.SmoothStep(0, 1, blendTime / Blend);
            for (int i = 0; i < 3; i++)
            {
                shown.P[i] = s.P[i] + offP[i] * (1 - w);
                shown.R[i] = Quaternion.Slerp(offR[i], Quaternion.identity, w) * s.R[i];
            }
            status = "Playing: " + name;
            playingFile = files.TryGetValue(clip, out var file) ? file + ".txt" : "built-in";
        }

        // Controller rotation that points the gorilla's fingers away from the body with
        // the palm up, worked out from where its finger bones actually sit.
        Quaternion HandRotation(bool left)
        {
            var outward = left ? Vector3.left : Vector3.right;
            var fallback = Quaternion.LookRotation(outward, Vector3.up) *
                           Quaternion.Euler(0, 0, left ? 90 : -90);
            return Aim(left, outward, Vector3.up, fallback);
        }

        // Fingers up, palm facing away from you.
        Quaternion PalmOut(bool left)
        {
            var fallback = Quaternion.Euler(0, left ? -90 : 90, 0) * Quaternion.Euler(-90, 0, 0);
            return Aim(left, Vector3.up, Vector3.forward, fallback);
        }

        // Controller rotation that makes the gorilla's fingers and palm face the given
        // directions, worked out from where its finger bones actually sit.
        Quaternion Aim(bool left, Vector3 point, Vector3 face, Quaternion fallback)
        {
            var middle = Bone(left ? "leftMiddle" : "rightMiddle");
            var thumb = Bone(left ? "leftThumb" : "rightThumb");
            if (!middle || !thumb) return fallback;
            var wrist = middle.parent;
            while (wrist && !thumb.IsChildOf(wrist)) wrist = wrist.parent;
            if (!wrist) return fallback;

            var toController = Quaternion.Inverse(parts[left ? 1 : 2].rotation);
            var fingers = toController * (middle.position - wrist.position).normalized;
            var thumbSide = toController * (thumb.position - wrist.position).normalized;
            var palm = Vector3.Cross(fingers, thumbSide) * (left ? -1 : 1);
            if (palm.sqrMagnitude < 0.01f) return fallback;

            return Quaternion.LookRotation(point, face) *
                   Quaternion.Inverse(Quaternion.LookRotation(fingers, palm));
        }

        static Transform Bone(string finger)
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object rig = GorillaTagger.Instance ? GorillaTagger.Instance.offlineVRRig : null;
            var map = rig?.GetType().GetField(finger, Any)?.GetValue(rig);
            return map?.GetType().GetField("fingerBone1", Any)?.GetValue(map) as Transform;
        }

        void StartEmote(string name)
        {
            if (emote == name) { emote = null; return; } // same key again stops it
            if (name == "emote1") armsOut = ArmsOut(shown.P[0], HandRotation(true), HandRotation(false));
            else if (!clips.ContainsKey(name))
            {
                Debug.Log($"[VRSimulator] {name} not recorded yet");
                return;
            }
            emote = name;
            current = null; // restart and blend in
        }

        // T-pose: arms fully out to the sides at shoulder height, palms up, for 3 seconds.
        static List<Frame> ArmsOut(Vector3 head, Quaternion leftHand, Quaternion rightHand)
        {
            const float Out = 1.3f, Down = 0.18f;
            var pose = new Frame
            {
                P = new[] { head, head + new Vector3(-Out, -Down, 0), head + new Vector3(Out, -Down, 0) },
                R = new[] { Quaternion.identity, leftHand, rightHand }
            };
            var end = pose;
            end.T = 3f;
            return new List<Frame> { pose, end };
        }

        static Frame Sample(List<Frame> clip, float t)
        {
            int b = 1;
            while (b < clip.Count - 1 && clip[b].T < t) b++;
            Frame x = clip[b - 1], y = clip[b];
            float k = Mathf.InverseLerp(x.T, y.T, t);
            var f = new Frame { T = t, P = new Vector3[3], R = new Quaternion[3] };
            for (int i = 0; i < 3; i++)
            {
                f.P[i] = Vector3.Lerp(x.P[i], y.P[i], k);
                f.R[i] = Quaternion.Slerp(x.R[i], y.R[i], k);
            }
            return f;
        }

        void Apply()
        {
            for (int i = 0; i < 3; i++)
            {
                parts[i].localPosition = shown.P[i];
                parts[i].localRotation = shown.R[i];
            }
            // Recorded sway only turns and tilts the head; up/down is all mouse.
            var sway = Quaternion.Slerp(Quaternion.identity, shown.R[0], HeadSway).eulerAngles;
            // Emotes keep all of their head movement, so recorded nods and tilts show.
            var level = emote != null ? shown.R[0] : Quaternion.Euler(0, sway.y, sway.z);
            var look = emote != null ? Quaternion.Euler(pitch, 0, 0) * shown.R[0]
                                     : Quaternion.Euler(pitch, sway.y, sway.z);
            parts[0].localRotation = look;
            // Move the eyes around the neck so the neck (and so the body) stays put.
            parts[0].localPosition = shown.P[0] + (level * neck - look * neck) * neckScale;
            view.Pitch = pitch;

            // Without a recorded jump clip, swing the hands up so they leave the floor.
            if (jumpLift > 0 && !clips.ContainsKey("jump"))
            {
                var lift = Vector3.up * jumpLift;
                parts[1].localPosition += lift;
                parts[2].localPosition += lift;
            }

            RaiseHand(1, raiseLeft, ref leftWeight, ref leftOffset, RestLeft,
                      ref leftShown, ref leftVelocity, leftPalm);
            RaiseHand(2, raiseRight, ref rightWeight, ref rightOffset, RestRight,
                      ref rightShown, ref rightVelocity, rightPalm);
        }

        void FixedUpdate()
        {
            var kb = Keyboard.current;
            if (!playing || !flying || kb == null || !FindParts() || !Allowed()) return;
            var body = GTPlayer.Instance.GetComponent<Rigidbody>();
            if (!body) return;

            var head = parts[0];
            float forward = (kb.wKey.isPressed ? 1 : 0) - (kb.sKey.isPressed ? 1 : 0);
            float side = (kb.dKey.isPressed ? 1 : 0) - (kb.aKey.isPressed ? 1 : 0);
            float up = (kb.spaceKey.isPressed ? 1 : 0) - (kb.leftCtrlKey.isPressed ? 1 : 0);
            var look = head.parent.rotation * Quaternion.Euler(pitch, 0, 0);
            var direction = look * new Vector3(side, 0, forward) + Vector3.up * up;

            body.linearVelocity = direction.normalized * (kb.leftShiftKey.isPressed ? FlyFastSpeed : FlySpeed);
            body.AddForce(-Physics.gravity, ForceMode.Acceleration); // hover when idle
        }

        Frame Capture(float t)
        {
            var f = new Frame { T = t, P = new Vector3[3], R = new Quaternion[3] };
            for (int i = 0; i < 3; i++)
            {
                f.P[i] = parts[i].localPosition;
                f.R[i] = parts[i].localRotation;
            }
            return f;
        }

        // Without real controllers the game marks both hands invalid and turns off their
        // collision. ConnectedControllerHandler has override flags that count them as connected.
        ViewCamera view;
        bool useLeft, useRight;  // hands under mouse control (buttons 5 and 4)
        bool leftGripped, rightGripped, fingersHooked;
        float jumpLift;          // built-in jump: how far the hands are raised
        string emote;            // emote being played, or null
        List<Frame> armsOut;     // built-in emote 1
        Vector3 neck;            // from the eyes to the neck pivot, in head space
        float neckScale = 1f;
        object handler;
        bool oldLeftOverride, oldRightOverride;

        void FakeControllers(bool on)
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static |
                                     BindingFlags.Public | BindingFlags.NonPublic;
            var type = typeof(GTPlayer).Assembly.GetType("ConnectedControllerHandler");
            var left = type?.GetField("overrideLeftEnable", Any);
            var right = type?.GetField("overrideRightEnable", Any);
            if (left == null || right == null)
            {
                Debug.LogWarning("[VRSimulator] Controller override not found; hands won't collide.");
                return;
            }

            if (on)
            {
                handler = type.GetProperty("Instance", Any)?.GetValue(null);
                if (handler == null)
                {
                    Debug.LogWarning("[VRSimulator] Controller handler not ready; toggle again in-game.");
                    return;
                }
                oldLeftOverride = (bool)left.GetValue(handler);
                oldRightOverride = (bool)right.GetValue(handler);
                left.SetValue(handler, true);
                right.SetValue(handler, true);
            }
            else if (handler != null)
            {
                left.SetValue(handler, oldLeftOverride);
                right.SetValue(handler, oldRightOverride);
                handler = null;
            }
        }

        // The game places your body at eyes + headRotation * offset. Pivoting on that
        // same offset means looking up or down can't drag the body around.
        void FindNeck()
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            neck = new Vector3(0, -0.11f, -0.1f); // fallback: below and behind the eyes
            neckScale = 1f;

            object rig = GorillaTagger.Instance ? GorillaTagger.Instance.offlineVRRig : null;
            var map = rig?.GetType().GetField("head", Any)?.GetValue(rig);
            var position = map?.GetType().GetField("trackingPositionOffset", Any)?.GetValue(map);
            var rotation = map?.GetType().GetField("trackingRotationOffset", Any)?.GetValue(map);
            if (position is Vector3 p && rotation is Vector3 r && p.magnitude > 0.01f)
                neck = Quaternion.Euler(r) * p;

            var size = rig?.GetType().GetField("lastScaleFactor", Any)?.GetValue(rig);
            if (size is float f && f > 0) neckScale = f / parts[0].parent.lossyScale.x;
            Debug.Log($"[VRSimulator] Neck offset {neck.ToString("F3")}, scale {neckScale}");
        }

        // The game's own camera only runs briefly, so we can measure where it sits.
        void ShowView()
        {
            var thirdPerson = GorillaTagger.Instance ? GorillaTagger.Instance.thirdPersonCamera : null;
            if (!thirdPerson) return;
            view.UseGameCamera(thirdPerson);
        }

        void SetPlaying(bool on)
        {
            if (on == playing) return;
            playing = on;
            FakeControllers(on);
            current = null;
            emote = null;
            jumpLift = 0;
            raiseLeft = raiseRight = false;
            leftWeight = rightWeight = 0;
            leftOffset = RestLeft;
            rightOffset = RestRight;
            leftShown = RestLeft;
            rightShown = RestRight;
            leftVelocity = rightVelocity = Vector3.zero;
            playingFile = null;
            ReleaseHands();
            flying = false;
            pitch = 0;
            rate = 1f;
            status = on ? "Simulator on" : "Simulator off";

            var thirdPerson = GorillaTagger.Instance ? GorillaTagger.Instance.thirdPersonCamera : null;

            if (!on)
            {
                view.Hide();
                foreach (var d in disabled) if (d) d.enabled = true;
                disabled.Clear();
                if (thirdPerson) thirdPerson.SetActive(thirdWasActive);
                if (looking)
                {
                    looking = false;
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                return;
            }

            shown = Capture(0);
            view.Show(parts[0]);
            thirdWasActive = thirdPerson && thirdPerson.activeSelf;
            ShowView();
            FindNeck();
            // Stop headset tracking from overwriting the replayed poses.
            foreach (var part in parts)
                foreach (var c in part.GetComponents<Behaviour>())
                {
                    var type = c.GetType().Name;
                    if (c.enabled && (type == "TrackedPoseDriver" || type == "XRController" || type == "ActionBasedController"))
                    {
                        c.enabled = false;
                        disabled.Add(c);
                    }
                }
        }

        void Record()
        {
            float t = Time.unscaledTime - recordStart;
            if (t < 0) { status = $"Recording '{recording}' in {Mathf.CeilToInt(-t)}"; return; }

            buffer.Add(Capture(t));
            status = $"RECORDING '{recording}' {RecordSeconds - t:0.0}s";
            if (t < RecordSeconds) return;

            if (buffer.Count > 1)
            {
                var centred = Centre(buffer);
                if (Array.IndexOf(Names, recording) >= 0)
                {
                    var file = NextFile(recording);
                    Save(file, buffer);
                    AddTake(recording, centred);
                    files[centred] = file;
                    status = $"Saved '{file}'";
                }
                else // emotes already have their number, so re-recording replaces them
                {
                    Save(recording, buffer);
                    clips[recording] = centred;
                    files[centred] = recording;
                    status = $"Saved '{recording}'";
                }
            }
            recording = null;
        }

        // Rotates and recentres a clip so "forward" matches the camera, whichever way
        // you were facing in your room when you recorded it.
        static List<Frame> Centre(List<Frame> frames)
        {
            Vector3 facing = Vector3.zero, middle = Vector3.zero;
            foreach (var f in frames)
            {
                facing += f.R[0] * Vector3.forward;
                middle += f.P[0];
            }
            facing.y = 0;
            middle /= frames.Count;
            middle.y = 0;
            var undo = facing.sqrMagnitude > 0.01f
                ? Quaternion.Inverse(Quaternion.LookRotation(facing)) : Quaternion.identity;

            var result = new List<Frame>(frames.Count);
            foreach (var f in frames)
            {
                var g = new Frame { T = f.T, P = new Vector3[3], R = new Quaternion[3] };
                for (int i = 0; i < 3; i++)
                {
                    g.P[i] = undo * (f.P[i] - middle);
                    g.R[i] = undo * f.R[i];
                }
                result.Add(g);
            }
            return result;
        }

        void Save(string name, List<Frame> frames)
        {
            var lines = new List<string>();
            foreach (var f in frames)
            {
                var v = new List<float> { f.T };
                for (int i = 0; i < 3; i++)
                    v.AddRange(new[] { f.P[i].x, f.P[i].y, f.P[i].z, f.R[i].x, f.R[i].y, f.R[i].z, f.R[i].w });
                lines.Add(string.Join(" ", v.ConvertAll(n => n.ToString("R", CultureInfo.InvariantCulture))));
            }
            File.WriteAllLines(Path.Combine(Folder, name + ".txt"), lines);
        }

        string NextFile(string name)
        {
            int i = 1;
            while (File.Exists(Path.Combine(Folder, name + i + ".txt"))) i++;
            return name + i;
        }

        void AddTake(string name, List<Frame> frames)
        {
            if (!takes.TryGetValue(name, out var list)) takes[name] = list = new List<List<Frame>>();
            list.Add(frames);
            clips[name] = frames;
        }

        void LoadTakes(string name)
        {
            // Give recordings from older versions a number (forward.txt -> forward1.txt).
            var old = Path.Combine(Folder, name + ".txt");
            if (File.Exists(old)) File.Move(old, Path.Combine(Folder, NextFile(name) + ".txt"));

            foreach (var path in Directory.GetFiles(Folder, name + "*.txt"))
            {
                var file = Path.GetFileNameWithoutExtension(path);
                if (!int.TryParse(file.Substring(name.Length), out _)) continue;
                var frames = Load(file);
                if (frames != null) { AddTake(name, frames); files[frames] = file; }
            }
        }

        // Random take, never the same one twice in a row.
        void PickTake(string name)
        {
            if (!takes.TryGetValue(name, out var list) || list.Count < 2) return;
            int i = UnityEngine.Random.Range(0, list.Count - 1);
            if (list[i] == clips[name]) i = list.Count - 1;
            clips[name] = list[i];
        }

        List<Frame> Load(string name)
        {
            var path = Path.Combine(Folder, name + ".txt");
            if (!File.Exists(path)) return null;
            try
            {
                var frames = new List<Frame>();
                foreach (var line in File.ReadAllLines(path))
                {
                    var v = Array.ConvertAll(line.Split(' '), s => float.Parse(s, CultureInfo.InvariantCulture));
                    var f = new Frame { T = v[0], P = new Vector3[3], R = new Quaternion[3] };
                    for (int i = 0, o = 1; i < 3; i++, o += 7)
                    {
                        f.P[i] = new Vector3(v[o], v[o + 1], v[o + 2]);
                        f.R[i] = new Quaternion(v[o + 3], v[o + 4], v[o + 5], v[o + 6]);
                    }
                    frames.Add(f);
                }
                if (frames.Count > 1) return Centre(frames);
            }
            catch (Exception e) { Debug.LogWarning($"[VRSimulator] Bad clip {name}: {e.Message}"); }
            return null;
        }

        void OnGUI()
        {
            var text = "[VR Sim] " + status;
            GUI.Label(new Rect(10, 10, 500, 25), text);
            if (!playing || playingFile == null) return;
            var small = new GUIStyle(GUI.skin.label) { fontSize = 10 }; // 3/4 of the default 13
            float x = 10 + GUI.skin.label.CalcSize(new GUIContent(text)).x + 8;
            GUI.Label(new Rect(x, 13, 500, 20), playingFile, small); // lowered to line up
        }
    }

    // Our own screen camera. It runs after the game has moved the player.
    [DefaultExecutionOrder(30000)]
    public class ViewCamera : MonoBehaviour
    {
        public const int First = 0, Third = 1, Shoulder = 2;
        const float FirstPersonFov = 95f, ThirdPersonFov = 80f, Distance = 2.5f;

        public int Mode;
        public float Pitch;

        Camera cam, gameCamera;
        GameObject gameHolder;
        Vector3 shoulderOffset = new Vector3(0.35f, 0.25f, -0.8f); // used until measured
        float shoulderFov = ThirdPersonFov, measureTime;
        bool measured;
        Transform head;
        int firstPersonMask;
        float height;

        public void Show(Transform headTransform)
        {
            var source = headTransform.GetComponent<Camera>();
            if (!source) return;
            head = headTransform;

            if (!cam)
            {
                var go = new GameObject("VRSimulatorCamera");
                DontDestroyOnLoad(go);
                cam = go.AddComponent<Camera>();
            }
            cam.CopyFrom(source);
            cam.stereoTargetEye = StereoTargetEyeMask.None;
            cam.targetTexture = null;
            cam.depth = source.depth + 10;
            cam.enabled = true;
            firstPersonMask = source.cullingMask;
            height = head.localPosition.y;
        }

        public void UseGameCamera(GameObject holder)
        {
            gameHolder = holder;
            gameCamera = holder.GetComponentInChildren<Camera>(true);
            bool measure = Mode == Shoulder && !measured && gameCamera;
            holder.SetActive(measure);
            measureTime = 0;
            if (cam && gameCamera) cam.depth = Mathf.Max(cam.depth, gameCamera.depth + 10);
        }

        public void Hide()
        {
            if (cam) cam.enabled = false;
        }

        void LateUpdate()
        {
            if (!cam || !cam.enabled || !head) return;

            // Follow height slowly so footstep bobbing doesn't shake third person.
            height = Mathf.Lerp(height, head.localPosition.y, 1f - Mathf.Exp(-3f * Time.deltaTime));
            var body = head.parent;
            var anchor = body.TransformPoint(new Vector3(0, height, 0));
            var rotation = body.rotation * Quaternion.Euler(Pitch, 0, 0);
            var position = head.position; // first person sits inside the head
            float fov = FirstPersonFov;
            int mask = firstPersonMask;

            if (Mode != First)
            {
                // Show the parts of your own gorilla that first person hides.
                int show = LayerMask.NameToLayer("MirrorOnly"), hide = LayerMask.NameToLayer("NoMirror");
                if (show >= 0) mask |= 1 << show;
                if (hide >= 0) mask &= ~(1 << hide);
                fov = ThirdPersonFov;
            }

            if (Mode == Third)
            {
                position = Behind(anchor, rotation * new Vector3(0, 0.3f, -Distance));
            }
            else if (Mode == Shoulder)
            {
                // Give the game's camera half a second to settle, note where it is
                // relative to the head, then switch it off again.
                if (!measured && gameCamera && gameHolder.activeSelf)
                {
                    measureTime += Time.deltaTime;
                    if (measureTime > 0.5f)
                    {
                        var offset = Quaternion.Inverse(rotation) *
                                     (gameCamera.transform.position - head.position);
                        if (offset.magnitude > 0.05f && offset.magnitude < 10f)
                        {
                            shoulderOffset = offset;
                            shoulderFov = gameCamera.fieldOfView;
                        }
                        measured = true;
                        gameHolder.SetActive(false);
                    }
                }
                position = Behind(anchor, rotation * shoulderOffset);
                fov = shoulderFov;
            }

            cam.fieldOfView = fov;
            cam.cullingMask = mask;
            cam.transform.SetPositionAndRotation(position, rotation);
        }

        // A point offset from the player, pulled in if a wall is in the way.
        static Vector3 Behind(Vector3 anchor, Vector3 offset)
        {
            float length = offset.magnitude, clear = length;
            var player = GTPlayer.Instance.transform;
            foreach (var hit in Physics.SphereCastAll(anchor, 0.15f, offset / length, length,
                                                      ~0, QueryTriggerInteraction.Ignore))
                if (hit.distance > 0 && !hit.transform.IsChildOf(player))
                    clear = Mathf.Min(clear, hit.distance);
            return anchor + offset / length * clear;
        }
    }
}
