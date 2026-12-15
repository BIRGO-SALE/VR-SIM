# VR-SIM
This is a 100% AI made mod for the VR game Gorilla Tag

# VR Simulator

A BepInEx mod for Gorilla Tag that lets you play on desktop while your head and hands replay movements you recorded in VR.

Version 1.14.2. It works offline, in private rooms and in casuals lobbies only. It turns itself off in public lobbies.

## Requirements

- Gorilla Tag (PC) with BepInEx 5
- A VR headset, to record your own animations

## Quick start

1. With your headset on, record idle (**F1**) and walking forward (**F2**).
2. On desktop, join a private room.
3. Press **T** to turn the simulator on.
4. Walk with **WASD**.

### General

| Key | Action |
|---|---|
| **T** | Simulator on or off |
| **W A S D** | Move |
| **Shift** | Sprint |
| **Space** (hold) | Jump animation (does not push you upward) |
| **V** | Cycle first person, third person, shoulder view |
| **Right click** + mouse | Look around and turn |

### Fly mode

| Key | Action |
|---|---|
| **X** | Fly on or off |
| **W A S D** | Fly where you're looking |
| **Space / Left Ctrl** | Up / down |
| **Left Shift** | Fly faster |

### Hands

| Key | Action |
|---|---|
| **Q** / **E** (hold) | Raise left / right hand, palm facing away |
| Mouse | Move raised hands |
| Scroll wheel | Push raised hands forward or back |
| **Mouse 5** / **Mouse 4** | Keep finger control of left / right hand |
| **Left click** | Pointer finger |
| **Right click** | Grip |
| **Both clicks** | Fist, including thumb |
| **Scroll wheel click** | Stop finger control from Mouse 4 and 5 |

While Mouse Button 4 or 5 control is toggled, moving the mouse looks around without holding right click.

### Emotes

Press **1–9** to play an emote, and press it again to stop. Moving also cancels it. Emote 1 has a built-in T-pose.

## Recording

Press a record key, wait for the 3-second countdown, then move for 5 seconds.

| Key | Records | Saved as |
|---|---|---|
| **F1** | Idle | `idle1.txt` |
| **F2** | Walk forward | `forward1.txt` |
| **F3** | Walk backward | `back1.txt` |
| **F4** | Move left | `left1.txt` |
| **F5** | Move right | `right1.txt` |
| **F6** | Sprint forward | `sprint1.txt` |
| **F7** | Jump | `jump1.txt` |
| **F8** | Sprint backward | `sprint_back1.txt` |
| **F9** | Sprint left | `sprint_left1.txt` |
| **F10** | Sprint right | `sprint_right1.txt` |
| **Ctrl + 1–9** | Emote | `emote1.txt` to `emote9.txt` |

Recording a movement again adds a new numbered take (`forward2.txt`, `forward3.txt`). The mod picks between takes at random. Recording an emote again replaces it.

Files are in `Gorilla Tag\BepInEx\config\VRSimulator`. To remove a take, delete its file and restart the game.

**Tips**

- Start moving during the countdown so the animation loops smoothly.
- Record on flat ground with open space.
- Record 2–4 takes of each walk for more variety.
- Without a sprint clip, the walk clip plays 1.5x faster.

## Settings

Edit `Gorilla Tag\BepInEx\config\com.wookw.vrsimulator.cfg` (created on first launch), then restart the game.

| Setting | Default | Meaning |
|---|---|---|
| `EnableRecordKeys` | `true` | Set to `false` to block all recording keys |
| `ToggleKey` | `T` | Key that turns the simulator on and off |
| `Sensitivity` | `1` | Mouse speed for Q/E hands (lower is slower) |
| `Smoothing` | `0.12` | Seconds the Q/E hands take to catch up |
