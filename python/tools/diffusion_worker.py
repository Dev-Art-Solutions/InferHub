#!/usr/bin/env python3
"""Text to image for InferHub, on diffusers (phase 46, catalogued in phase 48).

    python -u diffusion_worker.py

SIX RECIPES, AND FOUR OF THEM NEED SOMETHING PHASE 46 DID NOT HAVE. ``sdxl`` and ``sd15`` run at
fp16 on any card this project has ever asked for. ``flux-schnell`` is 12B and ``qwen-image`` is 20B
plus an 8.3B text encoder — *neither fits a 24 GB card at bf16*, and nf4 quantization is what makes
them one-card models. ``sd35-medium`` and ``sdxl-turbo`` fit fine and need a LICENCE DECISION that
is not ours to make. See ``../recipes/README.md``.

A RECIPE IS A MODEL; A MANIFEST IS A TOOL (phase-46 D3). The manifest is the operator's ceiling and
is what ``Tools:Allowed`` names; recipes are a catalogue this worker reads from
``INFERHUB_IMAGE_RECIPES``. Each one pins a Hugging Face repo AND A REVISION — "it worked in 3.16.0"
has to have an answer, and a repo's ``main`` is not one.

SIZES ARE A LIST, NOT A RANGE, and for SDXL that is load-bearing rather than fussy: it was trained on
a fixed set of aspect buckets, and a size outside them does not fail — it produces duplicated limbs
and doubled horizons, which reads as "this model is bad" rather than "you asked for 1000x1000". A
size the recipe does not have is refused with ``invalid_request`` naming the ones it does, and the
edge renders that as a 400 without reading the message.

WEIGHTS ARE NEVER FETCHED INSIDE A GENERATE REQUEST (v3.14.1, and it is why that release exists).
v3.14.0 let ``from_pretrained`` download on first use, inside the manifest's
``requestTimeoutSeconds``: on a fresh volume the first ``sdxl`` call spent 900 seconds downloading
and then returned 502, twice. So a recipe is only DECLARED once its weights are proven loadable, a
background thread does the fetching, and the worker RE-DECLARES when one lands
(``Worker.redeclare``). Phase 48 adds the other half: a ``pull`` op an operator drives from the hub,
which reports progress on the phase-26 model-command channel instead of guessing when to start.

``variant`` IS NOT ``dtype``, and conflating them cost 7 GB per model in v3.14.0. Passing
``torch_dtype=float16`` makes diffusers download the **fp32** files and cast them in memory; a repo
that carries ``*.fp16.safetensors`` at half the size only hands them over for ``variant="fp16"``.
Both are per-recipe fields, and a repo without the variant falls back loudly.

QUANTIZATION IS A PROPERTY OF THE RECIPE, NOT OF THE REQUEST (phase-48 D6). Two requests to
``qwen-image`` that quantized differently would produce different images from the same seed, and a
per-request knob would make reproducibility a function of a header nobody logged. An operator who
wants both ships two recipes with two ids.

ONE PIPELINE AT A TIME BY DEFAULT, SWAPPED INSIDE A WARM PROCESS (phase-48 D3). Loading FLUX is
40-90 s and a pool that restarted the process per recipe would pay that on every alternation, plus
the interpreter and the import of torch. ``INFERHUB_IMAGE_RESIDENT_RECIPES`` allows more than one
resident on a box with the VRAM for it; the default is 1 because the expensive default is the one
nobody realises they chose.

THE DEVICE IS LOGGED ON THE FIRST LINE (phase-39 D6). Four gigabytes of CUDA and a silent CPU
fallback is an afternoon of blaming the model. With ``INFERHUB_IMAGE_REQUIRE_GPU=1`` — the default —
this worker refuses to start at all when no CUDA device is reachable, and says which key to unset;
without a GPU only recipes marked ``cpuViable`` are offered, unless
``INFERHUB_IMAGE_ALLOW_SLOW_CPU=1`` says the operator has read both numbers and wants the slow one.

ADAPTERS ARE A RECIPE FIELD, AND A RECIPE WITH ADAPTERS IS A DISTINCT MODEL ID (phase-49 D1).
``qwen-image`` and ``qwen-360`` are two ids over one base, not one model with a flag: the router
keys on ``(capability, model)`` and a client asking for ``qwen-image`` must never receive a
panorama. Swapping only the LoRA on a base that is already resident is seconds rather than a minute,
and it is an optimisation this worker makes — invisible to the contract, reported in the timing.

A PROJECTION IS A DECLARED PROPERTY OF A RESULT (phase-49 D4), and a flat recipe says ``flat``
rather than omitting it. A 2048x1024 panorama and a 2048x1024 landscape photograph are the same
bytes in the same shape and are two different pictures; every client guesses from the aspect ratio
today, and it is wrong for every 2:1 photo.

EDITING IS A SECOND CAPABILITY KIND, NOT A FLAG ON THE FIRST (phase-50 D1). A recipe declares
``operations`` and this worker declares ``image`` for the ones that generate and ``image-edit`` for
the ones that edit — because the router keys on ``(kind, model)`` and nothing else, and it is a real
distinction: FLUX.1-schnell has no official inpainting pipeline and SDXL does. A client asking to
edit with a recipe that only generates is refused by name.

OPENAI'S MASK CONVENTION IS INVERTED FROM THE LIBRARY'S (phase-50 D2), and this is the one place in
the whole track where a picture is worth more than a paragraph. OpenAI's edits API treats FULLY
TRANSPARENT pixels as the area to edit; ``diffusers`` takes a mask where WHITE is the area to
inpaint. These are opposite. Everybody gets it wrong once, and the failure mode is "it edited
everything except what I selected", which reads as a broken model. THE CONVERSION HAPPENS HERE
rather than at the edge, because converting one to the other means reading an alpha channel — and
nothing in InferHub's C# ever decodes a pixel (phase-46 D6). A mask with no alpha channel under the
OpenAI convention is refused rather than guessed at: a fully opaque "mask" means "edit nothing",
which no caller ever intends, and reading it as "edit everything" would be a silent substitution of
the most destructive possible interpretation.

STRENGTH IS REPORTED AS THE STEPS THAT ACTUALLY RAN (phase-50 D3). ``diffusers`` starts an
image-to-image run partway down the schedule, so ``strength: 0.6`` at 30 steps denoises for 18 of
them. Metering the asked-for 30 would bill for work nobody did, which is phase-42 D7's rule about
the unit the work is in, applied to a knob rather than a modality.

THE SEAM IS MEASURED AND REPORTED ALWAYS, AND REPAIRED ONLY BECAUSE SOMEBODY ASKED (phase-49 D5,
amended in phase 55). An equirectangular render whose left edge does not continue into its right
edge is not a failure anybody can see — it is a panorama that wraps wrongly, and the person who
finds out is wearing a headset three days later. So the mean absolute difference between the first
and last columns is reported on every panorama, and over the node's threshold it is a WARNING rather
than a failed job: a visible seam is the operator's own aesthetic judgement, and failing the job
would be the tool overriding the person. What phase 55 added is the ASKING: a request that carries
``seam_repair`` gets one, up to the ceiling ``INFERHUB_IMAGE_SEAM_REPAIR`` sets. Nothing repairs by
default and no threshold ever triggers a repair — a number that decides to spend somebody's GPU is
the same overriding, wearing a helpful expression. A repair that did not lower the number is
DISCARDED and both numbers are reported.

A PANORAMA CAN COME BACK AS A CUBEMAP, AND ONLY BECAUSE SOMEBODY ASKED (phase 88). ``reproject:
"cubemap"`` cuts the finished panorama, after the seam, into six square faces in one strip in the
OpenGL order +X -X +Y -Y +Z -Z. The reported width and height stay the render's, because that is
what was metered, and ``projection: "cubemap"`` is what says the bytes are a strip.

NOTHING IS RETAINED. Images are written into the node's per-request scratch directory and named
back; the node deletes the whole directory in a ``finally``. The prompt is never logged, at any
level, by anything here — it is content in exactly the sense design rule 7 means. The recipe's
TRIGGER PHRASE is not: it is a constant of the model, it is the answer to "why does this not look
like a panorama", and a diagnosis nobody can see is not one.
"""

from __future__ import annotations

import glob
import json
import os
import sys
import threading
import time
from typing import Any

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

# Phase 191: lip sync is a module beside this file. Loaded through importlib (the tests) this directory is not on the
# path the way it is for `python diffusion_worker.py`, so it is put there.
if os.path.dirname(os.path.abspath(__file__)) not in sys.path:
    sys.path.insert(1, os.path.dirname(os.path.abspath(__file__)))

import lipsync  # noqa: E402
from inferhub_worker import (  # noqa: E402
    ERROR_INVALID_REQUEST,
    ERROR_MODEL_UNAVAILABLE,
    Request,
    ToolError,
    Worker,
)

TOOL_ID = "diffusion"

DEFAULT_RECIPES = "/opt/inferhub/recipes"

# What is on the card right now, most-recently-used last. Bounded by RESIDENT_RECIPES; the node's
# VramBudget knows the same numbers from the same recipe files and admits work against them, but
# this dict is the truth about this process and it is what the result frame reports back.
_loaded: dict[str, Any] = {}
_loaded_lock = threading.RLock()

# The base each resident pipeline was built from, so a recipe that differs from a resident one only
# by its adapters can take the pipeline over instead of loading a second copy of a 20B transformer.
_base_of: dict[str, tuple] = {}

_device: str = "cpu"

# What this box would offer if every recipe's weights were present — set once at startup, after the
# licence and CPU gates. `pull` and `delete` re-declare against it so the fleet learns about a model
# that has just landed (or just left) without waiting for a restart.
_offerable: list[str] = []

# Phase 121: whether main() chose the device and weighed the catalogue (a worker that started with no recipes did not).
_weighed = False
_worker: Worker | None = None


def log(message: str) -> None:
    """stderr, relayed into the node's log under this tool's id. NEVER the prompt."""
    print(f"[{TOOL_ID}] {message}", file=sys.stderr, flush=True)


def recipes_directories() -> list[str]:
    """
    The shipped directory, then the one the node writes derived recipes to (phase 121), joined with the platform's
    path separator. An empty entry is the image's own default, which is what an unset variable always meant.
    """
    value = os.environ.get("INFERHUB_IMAGE_RECIPES") or ""
    return [entry or DEFAULT_RECIPES for entry in value.split(os.pathsep)] or [DEFAULT_RECIPES]


def recipes_directory() -> str:
    """For log lines: every directory read, in order."""
    return os.pathsep.join(recipes_directories())


def flag(name: str, default: bool = False) -> bool:
    value = os.environ.get(name)
    return default if value is None or value == "" else value not in ("0", "false", "False")


def resident_limit() -> int:
    try:
        return max(1, int(os.environ.get("INFERHUB_IMAGE_RESIDENT_RECIPES") or "1"))
    except ValueError:
        return 1


def vram_budget_mib() -> int:
    """
    ``Node:Vram:BudgetMiB`` minus ``Node:Vram:ReserveMiB``, or 0 when the node declared no budget
    (phase 60).

    Absent is not zero and the two must not be conflated: no variable means no gate, which is
    exactly what a node with no declared budget does. A worker that read a missing value as 0 would
    refuse the whole catalogue.
    """
    try:
        return max(0, int(os.environ.get("INFERHUB_IMAGE_VRAM_BUDGET_MIB") or "0"))
    except ValueError:
        return 0


def seam_warn_threshold() -> float:
    """
    ``Tools:Image:SeamWarnThreshold``. Invariant parsing, always — a decimal comma here would be a
    threshold nobody typed, on exactly the hosts nobody runs CI on.
    """
    try:
        return float(os.environ.get("INFERHUB_IMAGE_SEAM_WARN_THRESHOLD") or "0.08")
    except ValueError:
        log("INFERHUB_IMAGE_SEAM_WARN_THRESHOLD is not a number; using 0.08")
        return 0.08


SEAM_REPAIR_OFF = "off"
SEAM_REPAIR_BLEND = "blend"
SEAM_REPAIR_DIFFUSE = "diffuse"
SEAM_REPAIR_ANY = "any"

SEAM_REPAIR_MECHANISMS = (SEAM_REPAIR_BLEND, SEAM_REPAIR_DIFFUSE)


def seam_repair_ceiling() -> str:
    """
    ``Tools:Image:SeamRepair`` — what an OPERATOR permits, which the request then chooses within.

    Two gates, in phase-41 D2's shape: the node's key is a ceiling the caller can never raise, the
    same way ``Tools:Allowed`` is one the hub can never raise. An unreadable value is read as
    ``off``: the safe direction for a key whose other values spend a GPU.
    """
    value = (os.environ.get("INFERHUB_IMAGE_SEAM_REPAIR") or SEAM_REPAIR_OFF).strip().lower()

    if value in (SEAM_REPAIR_OFF, SEAM_REPAIR_BLEND, SEAM_REPAIR_DIFFUSE, SEAM_REPAIR_ANY):
        return value

    log(f"INFERHUB_IMAGE_SEAM_REPAIR is '{value}', which is not a mode; repair is off")
    return SEAM_REPAIR_OFF


def accepted_licenses() -> set[str]:
    """
    ``Tools:Image:AcceptedLicenses``, lower-cased.

    A BLANK ENTRY IS IGNORED, NOT COUNTED. An array that arrives from a container's environment
    cannot have an element *removed* — ``-e Tools__Image__AcceptedLicenses__0=`` is the only lever
    ``docker run`` gives you — and a blank that matched a licence with a blank id would be a grant
    nobody typed. Same bug the v3.10.0 note records for ``Tools:Allowed``.
    """
    raw = os.environ.get("INFERHUB_IMAGE_ACCEPTED_LICENSES") or ""
    return {entry.strip().lower() for entry in raw.split(",") if entry.strip()}


# ---- the catalogue -----------------------------------------------------------------------------


def licence_of(recipe: dict[str, Any]) -> dict[str, Any]:
    licence = recipe.get("license")
    return licence if isinstance(licence, dict) else {}


def is_permissive(recipe: dict[str, Any]) -> bool:
    """
    Absent metadata is treated as NOT permissive, on purpose.

    A recipe that forgot to say is a recipe nobody has read the licence of, and defaulting to
    "permissive" would make the consent opt-out by accident of a missing field.
    """
    return licence_of(recipe).get("permissive") is True


def licence_id(recipe: dict[str, Any]) -> str:
    return str(licence_of(recipe).get("id") or "unknown").strip()


def is_licensed(recipe: dict[str, Any], accepted: set[str]) -> bool:
    return is_permissive(recipe) or licence_id(recipe).lower() in accepted


def load_recipes() -> dict[str, dict[str, Any]]:
    """Every ``*.json`` in the recipe directory. A broken one is skipped and logged, never fatal."""
    found: dict[str, dict[str, Any]] = {}

    paths = [
        path
        for directory in recipes_directories()
        for path in sorted(glob.glob(os.path.join(directory, "*.json")))
    ]

    for path in paths:
        try:
            with open(path, encoding="utf-8") as handle:
                recipe = json.load(handle)
        except (OSError, json.JSONDecodeError) as error:
            log(f"skipping {os.path.basename(path)}: {error}")
            continue

        identifier = recipe.get("id")
        if not identifier:
            log(f"skipping {os.path.basename(path)}: no 'id'")
            continue

        # A pin is not optional. Without it "which weights are in 3.16.0" has no answer, and two
        # builds of the same tag can contain different models (phase-39 D9, phase-42 D2).
        if not recipe.get("revision"):
            log(f"skipping {identifier}: 'revision' is required — pin a commit sha, not a branch")
            continue

        if is_video(recipe) and (reason := video_declaration_problem(recipe)):
            log(f"skipping {identifier}: {reason}")
            continue

        if lipsync.is_lipsync(recipe) and (reason := lipsync.declaration_problem(recipe)):
            log(f"skipping {identifier}: {reason}")
            continue

        # The shipped catalogue wins a clash: the node never writes an id that is taken, so a clash is a hand edit.
        found.setdefault(identifier, recipe)

    return found


def video_declaration_problem(recipe: dict[str, Any]) -> str | None:
    """
    Why this video recipe cannot be offered, or ``None``. Phase 58, D4.

    Every one of these is a **plausible non-failure** if it is let through — the class 57 D4 spent a
    day on. A missing ``fps`` used to fall back to 16, which encodes CogVideoX's 49 frames at twice
    their rate: not an error, a clip that plays at double speed and a model that reads as bad at
    motion. A missing ``durations`` list is a recipe every request refuses at the moment somebody is
    waiting for it, and a ``defaults.seconds`` outside that list is the same refusal for the caller
    who named nothing at all — the one who was trusting the recipe.

    So the answer is given before the capability is declared (41 D6's withdraw-before-the-first-
    failure), naming the field to add.
    """
    if not recipe.get("fps"):
        return (
            "a video recipe must declare \"fps\" — the rate the model was TRAINED at. There is no "
            "default: encoding at the wrong rate is not an error, it is a clip that plays at the "
            "wrong speed."
        )

    if not durations_of(recipe):
        return "a video recipe must declare a \"durations\" list of {\"seconds\", \"frames\"} pairs"

    default_seconds = (recipe.get("defaults") or {}).get("seconds")

    if default_seconds is not None and not any(
        abs(pair["seconds"] - float(default_seconds)) < 1e-9 for pair in durations_of(recipe)
    ):
        offered = ", ".join(f"{pair['seconds']:g}" for pair in durations_of(recipe))
        return (
            f"its defaults.seconds is {float(default_seconds):g}, which is not in its own durations "
            f"({offered}) — every request that does not name a duration would be refused"
        )

    # Phase 189, D5: an extension window must sit on the model's 4k+1 frame grid, or the pipeline rounds it and
    # the stitched clip has a frame too few or too many where the new part meets the old.
    if EXTEND in operations_of(recipe):
        windows = extensions_of(recipe)

        if not windows:
            return (
                "a recipe that does \"extend\" must declare \"extensions\": a list of "
                "{\"seconds\", \"frames\", \"context\"} windows"
            )

        for window in windows:
            if (window["frames"] + window["context"] - 1) % 4 != 0:
                return (
                    f"its extension of {window['seconds']:g} s has frames + context = "
                    f"{window['frames'] + window['context']}, which is not on the 4k+1 frame grid"
                )

    return None


def extensions_of(recipe: dict[str, Any]) -> list[dict[str, Any]]:
    """The ``(seconds, frames, context)`` windows a recipe extends a clip by (phase 189, D5)."""
    declared = recipe.get("extensions")

    if not isinstance(declared, list):
        return []

    windows = []

    for entry in declared:
        if isinstance(entry, dict) and entry.get("seconds") and entry.get("frames") and entry.get("context"):
            windows.append(
                {"seconds": float(entry["seconds"]), "frames": int(entry["frames"]), "context": int(entry["context"])}
            )

    return windows


_vram_total_mib: int | None = None


def select_device() -> str:
    """``cuda`` when it is reachable, else ``cpu``. Said out loud either way."""
    global _vram_total_mib

    try:
        import torch
    except ImportError as error:  # pragma: no cover - the image asserts this at build time
        raise SystemExit(f"[{TOOL_ID}] torch is not importable: {error}") from error

    if torch.cuda.is_available():
        name = torch.cuda.get_device_name(0)
        free, total = torch.cuda.mem_get_info()
        _vram_total_mib = total // (1024 ** 2)
        log(f"device: cuda ({name}), {free // (1024 ** 2)} MiB free of {_vram_total_mib} MiB")
        return "cuda"

    # The CUDA-is-present-but-unusable case, said plainly. Under WSL2 there are no /dev/nvidia*
    # nodes and the only honest signal is whether the driver library loads, so "no GPU" here can
    # mean a container started without --gpus, a runtime without `compute` in
    # NVIDIA_DRIVER_CAPABILITIES, or genuinely no card. All three look identical from in here.
    log("device: cpu — no CUDA device is reachable (no --gpus, no `compute` capability, or no card)")
    return "cpu"


def dtype_of(recipe: dict[str, Any]):
    """
    The recipe's ``dtype``, honoured. FLUX, SD 3.5 and Qwen-Image are bf16 models and loading them
    at fp16 produces black images on some cards rather than an error — the exact failure phase-46
    D8 refuses to ship for a different reason.
    """
    import torch

    if _device != "cuda":
        return torch.float32

    return {
        "float16": torch.float16,
        "fp16": torch.float16,
        "bfloat16": torch.bfloat16,
        "bf16": torch.bfloat16,
        "float32": torch.float32,
    }.get(str(recipe.get("dtype") or "float16").lower(), torch.float16)


def _quiet(_message: str) -> None:
    """A refusal already logged at startup, not repeated on every re-declaration."""


def offered(recipes: dict[str, dict[str, Any]], device: str, quiet: bool = False) -> list[str]:
    """
    Which recipes this box will actually accept work for, before readiness is considered.

    Three gates, and all are refusals rather than warnings because the cost lands on somebody else:
    a recipe that is not ``cpuViable`` on a CPU-only node is *not declared*, so the hub never routes
    to it (41 D6's withdraw-on-failure, applied before the first failure), and a recipe whose
    licence the operator has not accepted is not declared either — accepting a licence on somebody's
    behalf is the one thing in this phase that is definitely not ours to do.
    """
    accepted = accepted_licenses()
    budget_mib = vram_budget_mib()
    viable: list[str] = []

    for identifier in sorted(recipes):
        recipe = recipes[identifier]

        if not is_licensed(recipe, accepted):
            (_quiet if quiet else log)(
                f"not offering '{identifier}': its licence is '{licence_id(recipe)}', which is not "
                f"permissive and is not in Tools:Image:AcceptedLicenses. Read it at "
                f"{licence_of(recipe).get('url') or 'the model repository'} and, if you accept it, "
                f"add \"{licence_id(recipe)}\" to that list."
            )
            continue

        # Phase 191, D4: lip sync is off until the owner turns it on. Its licence is a second, separate grant.
        if lipsync.is_lipsync(recipe) and not flag("INFERHUB_IMAGE_LIPSYNC"):
            (_quiet if quiet else log)(
                f"not offering '{identifier}': lip sync is off on this node. Set Tools:Image:LipSync:Enabled=true to "
                "offer it; every request must then state that the people in the clip agreed."
            )
            continue

        if device != "cuda" and not recipe.get("cpuViable") and not flag("INFERHUB_IMAGE_ALLOW_SLOW_CPU"):
            (_quiet if quiet else log)(
                f"not offering '{identifier}' on a CPU-only node: it is not marked cpuViable. "
                "Set Tools:Image:AllowSlowCpu=true to offer it anyway (minutes per image)."
            )
            continue

        # Phase 60, found on the verification day. THE NODE ALREADY REFUSES THESE — and the worker
        # prefetched them anyway, because this gate did not exist: `wan-t2v-14b-720p` declares
        # 24 000 MiB, a 24 GB box refuses it at startup by name, and the fetch planner below then
        # queued ~75 GB of weights for a recipe the hub would never be told about. Not a routing
        # hole; a disk-and-bandwidth one, and one nobody would see until the volume filled.
        #
        # The same shape as the licence gate above it (48 D5): the node decides what it DECLARES,
        # and the worker is the lock on the process that would actually spend the resource.
        if budget_mib > 0 and int(recipe.get("vramMiB") or 0) > budget_mib:
            (_quiet if quiet else log)(
                f"not offering '{identifier}': it needs {recipe.get('vramMiB')} MiB and this node "
                f"budgets {budget_mib} MiB for models (Node:Vram:BudgetMiB minus "
                "Node:Vram:ReserveMiB). Its weights are not fetched either."
            )
            continue

        viable.append(identifier)

    return viable


def pipeline_class(name: str):
    import diffusers

    cls = getattr(diffusers, name, None)

    if cls is None:
        raise ToolError(f"diffusers has no pipeline class '{name}'", ERROR_INVALID_REQUEST)

    return cls


# ---- video (phase 57) --------------------------------------------------------------------------

MEDIA_IMAGE = "image"
MEDIA_VIDEO = "video"


def media_of(recipe: dict[str, Any]) -> str:
    """
    What this recipe produces. **Absent means ``image``** — phase-40 D1's "null is today's behaviour"
    for the third time, which is why the seven recipes that predate phase 57 changed by zero bytes.
    """
    media = str(recipe.get("media") or MEDIA_IMAGE).lower()

    # Phase 191: a lip-sync recipe is neither; it is declared under its own kind and nowhere else.
    if media == lipsync.MEDIA_LIPSYNC:
        return lipsync.MEDIA_LIPSYNC

    return MEDIA_VIDEO if media == MEDIA_VIDEO else MEDIA_IMAGE


def is_video(recipe: dict[str, Any]) -> bool:
    return media_of(recipe) == MEDIA_VIDEO


def can_encode_video() -> bool:
    """
    Whether an mp4 can actually be written here (phase-57 D8).

    ``diffusers.utils.export_to_video`` **warns and silently drops to an OpenCV ``mp4v`` writer**
    when ``imageio`` is absent — a container that plays badly, produced by a code path nobody chose,
    on a job that already cost minutes of card. So this is asked *before* the capability is declared:
    a node that cannot encode does not offer video at all (46 D7's withdraw-before-the-first-failure)
    rather than accepting work it will finish badly.
    """
    try:
        import imageio

        imageio.plugins.ffmpeg.get_exe()
        return True
    except Exception as error:  # noqa: BLE001 - any failure here means "cannot encode"
        log(f"video is not offered: no usable ffmpeg for imageio ({error}). Install imageio-ffmpeg.")
        return False


def named_dtype(name: Any, default: Any = None):
    """A dtype the recipe named, resolved without inference. Unknown falls back to the default."""
    import torch

    if not name:
        return default

    return {
        "float16": torch.float16,
        "fp16": torch.float16,
        "bfloat16": torch.bfloat16,
        "bf16": torch.bfloat16,
        "float32": torch.float32,
        "fp32": torch.float32,
    }.get(str(name).lower(), default)


def durations_of(recipe: dict[str, Any]) -> list[dict[str, Any]]:
    """
    The ``(seconds, frames)`` pairs this recipe offers.

    **Whole seconds map to frame counts because the two grids do not meet** (57 D5): a latent video
    pipeline puts frames on a 4k+1 grid, so 81 frames at 16 fps is 5.0625 seconds, and OpenAI's
    Videos API takes ``seconds`` as small integers. The label is what a caller says and the measured
    duration is what the response reports.
    """
    offered_durations = recipe.get("durations")

    if not isinstance(offered_durations, list):
        return []

    pairs = []

    for entry in offered_durations:
        if isinstance(entry, dict) and entry.get("seconds") and entry.get("frames"):
            pairs.append({"seconds": float(entry["seconds"]), "frames": int(entry["frames"])})

    return pairs


def fps_of(recipe: dict[str, Any]) -> float:
    """
    The rate the model was trained at. **Not a caller's knob** (57's non-goals): re-timing frames at
    encode changes how fast the world moves in the clip, and the only honest setting is the trained
    one until somebody measures the others.

    **There is no default, and phase 58 D4 deleted the 16 that used to be one.** Wan is 16 and
    CogVideoX-2b is 8; a fallback is a guess about somebody else's model, and the clip it produces
    plays at the wrong speed rather than failing. `load_recipes` refuses to offer a video recipe
    without it, so this raise is the second lock on a door the declaration gate already shut.
    """
    declared = recipe.get("fps")

    if not declared:
        raise ToolError(
            f"'{recipe['id']}' declares no \"fps\". A video recipe must name the rate the model was "
            "trained at.",
            ERROR_INVALID_REQUEST,
        )

    return float(declared)


def resolve_duration(recipe: dict[str, Any], payload: dict[str, Any]) -> tuple[int, float]:
    """
    Returns ``(frames, fps)`` for the ``seconds`` a caller asked for, or refuses naming the list.

    A frame count is never invented: an unoffered value is refused rather than rounded, because a
    caller who asks for six seconds and silently gets five has a clip that is fine and wrong — the
    failure shape phase-49 D3 refuses in the same words.
    """
    pairs = durations_of(recipe)
    fps = fps_of(recipe)

    if not pairs:
        raise ToolError(
            f"'{recipe['id']}' declares no durations, so this node cannot decide how long a clip "
            "should be. Add a \"durations\" list to the recipe.",
            ERROR_INVALID_REQUEST,
        )

    asked = payload.get("seconds")

    if asked is None:
        asked = (recipe.get("defaults") or {}).get("seconds")

    if asked is None:
        return pairs[-1]["frames"], fps

    for pair in pairs:
        if abs(pair["seconds"] - float(asked)) < 1e-9:
            return pair["frames"], fps

    available = ", ".join(f"{pair['seconds']:g}" for pair in pairs)

    raise ToolError(
        f"'{recipe['id']}' cannot render {float(asked):g} seconds. It offers: {available}. "
        f"A frame count is fixed by the model's latent grid, so an unoffered duration is refused "
        f"rather than rounded to the nearest one.",
        ERROR_INVALID_REQUEST,
    )


def export_video(frames: Any, path: str, fps: float, waveform: Any = None, sample_rate: int | None = None) -> None:
    """
    Write the mp4. ``imageio`` is checked at declaration time (``can_encode_video``) and again here,
    because a worker that lost its encoder between the two should fail the job rather than write a
    container nobody asked for.

    With a waveform (phase 188, D4) the picture is written first and the sound laid over it by the
    same vendored ffmpeg: ``-c:v copy`` so the frames are not encoded twice, AAC for the sound.
    ``diffusers.utils.encode_video`` would do it in one call and import PyAV, a second encoder beside
    the one 57 D2 pinned.
    """
    from diffusers.utils import export_to_video

    import imageio

    ffmpeg = imageio.plugins.ffmpeg.get_exe()

    if waveform is None:
        export_to_video(list(frames), path, fps=int(round(fps)))
        return

    silent = path + ".picture.mp4"
    sound = path + ".sound.wav"

    try:
        export_to_video(list(frames), silent, fps=int(round(fps)))
        write_wav(waveform, sound, int(sample_rate or 44_100))
        mux(ffmpeg, silent, sound, path)
    finally:
        for leftover in (silent, sound):
            try:
                os.remove(leftover)
            except OSError:
                pass


def write_wav(waveform: Any, path: str, sample_rate: int) -> None:
    """
    A mono waveform in ``[-1, 1]`` as 16-bit PCM, with the standard library. Clipped, not scaled: a
    model that overshoots is heard as a clipped peak rather than as the whole clip turned down.
    """
    import wave

    import numpy as np

    samples = waveform.detach().float().cpu().numpy() if hasattr(waveform, "detach") else np.asarray(waveform)
    samples = np.clip(samples.reshape(-1).astype(np.float32), -1.0, 1.0)
    pcm = (samples * 32767.0).astype("<i2")

    with wave.open(path, "wb") as writer:
        writer.setnchannels(1)
        writer.setsampwidth(2)
        writer.setframerate(sample_rate)
        writer.writeframes(pcm.tobytes())


def mux(ffmpeg: str, picture: str, sound: str, path: str) -> None:
    """Lay the sound over the picture. ``-shortest`` so a waveform a few ms long does not add a frozen frame."""
    import subprocess

    completed = subprocess.run(
        [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", picture, "-i", sound,
         "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
         "-shortest", "-movflags", "+faststart", path],
        capture_output=True,
        text=True,
        check=False,
    )

    if completed.returncode != 0:
        # ffmpeg's own words, which name files in scratch and codecs, never content.
        raise ToolError(
            f"could not add the sound to the clip (ffmpeg exit {completed.returncode}: "
            f"{(completed.stderr or '').strip()[:300]})",
            ERROR_INVALID_REQUEST,
        )


def has_audio(recipe: dict[str, Any]) -> bool:
    """Whether this recipe's model makes sound with the picture (phase 188, D4). Absent means silent."""
    return recipe.get("audio") is True


def audio_rate(pipe: Any, recipe: dict[str, Any]) -> int:
    """The waveform's rate: the recipe's if it names one, else the pipeline's own (Kandinsky: 44.1 kHz)."""
    declared = recipe.get("audioSampleRate")

    if declared:
        return int(declared)

    return int(getattr(pipe, "audio_sample_rate", None) or 44_100)


def require_guidance(recipe: dict[str, Any], guidance: float) -> None:
    """
    A distilled recipe runs at one guidance and no other (phase 188). Kandinsky 6's PiFlow scheduler
    raises at anything but 1.0 — after the model has loaded; this refuses before, naming the value.
    """
    fixed = recipe.get("fixedGuidance")

    if fixed is None or abs(float(fixed) - guidance) < 1e-9:
        return

    raise ToolError(
        f"'{recipe['id']}' is distilled to run at guidance {float(fixed):g} and no other; this request "
        f"asked for {guidance:g}. Drop {VIDEO_GUIDANCE_HEADER} or send {float(fixed):g}.",
        ERROR_INVALID_REQUEST,
    )


VIDEO_GUIDANCE_HEADER = "X-InferHub-Video-Guidance"


def fit_picture(picture: Any, width: int, height: int):
    """
    The caller's picture at the clip's size, centre-cropped to its aspect first (phase 188, D3).

    A pipeline resizes to ``width x height`` without asking, so a portrait photograph sent for a
    landscape clip would come back as a stretched face — not an error, a clip that looks wrong. The
    crop keeps the middle, which is where a subject usually is; the docs say so.
    """
    from PIL import Image

    picture = picture.convert("RGB")
    source_width, source_height = picture.size
    target = width / height

    if source_width / source_height > target:
        crop_width = max(1, round(source_height * target))
        left = (source_width - crop_width) // 2
        picture = picture.crop((left, 0, left + crop_width, source_height))
    else:
        crop_height = max(1, round(source_width / target))
        top = (source_height - crop_height) // 2
        picture = picture.crop((0, top, source_width, top + crop_height))

    return picture.resize((width, height), Image.LANCZOS)


def animate_pipeline(pipe: Any, recipe: dict[str, Any]):
    """
    The pipeline a picture goes through (phase 188, D3). A recipe that names ``animatePipeline`` gets
    it derived over the SAME loaded components — 50 D1's edit move, no second copy on the card; one
    that does not takes ``image=`` on its own pipeline (Kandinsky 6).

    Not ``from_pipe``, found by running Wan 2.2: diffusers 0.44's ``from_pipe`` ends with
    ``new_pipeline.to(dtype=...)``, which defaults to float32 — it cast the bf16 5B transformer to
    fp32 (twice the memory, past a 24 GB card) and the fp32 VAE to whatever dtype was passed, so no
    argument keeps a mixed-dtype recipe intact. This does what ``from_pipe`` does before that line —
    the components, plus the config values the new class takes (``expand_timesteps`` for Wan 2.2) —
    and nothing after it. The modules are shared, so their dtypes and offload hooks stay as loaded.
    """
    name = recipe.get("animatePipeline")

    if not name:
        return pipe

    try:
        derived = derive_pipeline(pipeline_class(str(name)), pipe)
    except Exception as error:  # noqa: BLE001
        raise ToolError(
            f"'{recipe['id']}' declares animatePipeline '{name}', but diffusers cannot derive it from "
            f"{type(pipe).__name__} ({type(error).__name__}: {error}).",
            ERROR_INVALID_REQUEST,
        ) from error

    derived.set_progress_bar_config(disable=True)
    return derived


def derive_pipeline(cls: Any, pipe: Any) -> Any:
    """``cls`` over ``pipe``'s own modules and config, never re-cast (see animate_pipeline)."""
    import inspect

    components = dict(pipe.components)
    config = {key: value for key, value in dict(pipe.config).items() if key not in components}
    taken = {}

    for name, parameter in inspect.signature(cls.__init__).parameters.items():
        if name == "self" or parameter.kind in (parameter.VAR_POSITIONAL, parameter.VAR_KEYWORD):
            continue
        if name in components:
            taken[name] = components[name]
        elif name in config:
            taken[name] = config[name]
        elif "_" + name in config:
            taken[name] = config["_" + name]
        elif parameter.default is inspect.Parameter.empty:
            raise ValueError(f"{cls.__name__} needs '{name}', which {type(pipe).__name__} does not have")

    return cls(**taken)


# ---- readiness (v3.14.1) -----------------------------------------------------------------------
#
# "Are this recipe's weights here?" has exactly one reliable answer, and it was found by running the
# published v3.14.0 image against a half-downloaded cache:
#
#   snapshot_download(local_files_only=True)      returns OK with the UNet entirely absent — it
#                                                 resolves the snapshot folder and verifies nothing
#   DiffusionPipeline.download(local_files_only=True)   same, equally useless
#   from_pretrained(local_files_only=True)        RAISES, correctly, naming what is missing
#
# Only the third asks the question the next request will ask. But it also loads the model, so it is
# not something to do casually — hence a MARKER FILE: the prefetch proves loadability once, writes
# the marker, and every later boot trusts it. A marker without weights self-heals (the prefetch runs
# again, finds everything cached, and completes in seconds); weights without a marker cost one
# background load. Neither costs a caller anything.


def hf_home() -> str:
    return os.environ.get("HF_HOME") or os.path.join("/data", "tools", "hf")


def adapters_of(recipe: dict[str, Any]) -> list[dict[str, Any]]:
    adapters = recipe.get("adapters")
    return [entry for entry in adapters if isinstance(entry, dict) and entry.get("repo")] if isinstance(adapters, list) else []


def adapter_fingerprint(recipe: dict[str, Any]) -> str:
    """
    Part of the readiness marker, so a recipe whose adapter revision moved is re-proved rather than
    trusted. The base is unchanged and already cached, so being wrong here costs seconds — but
    trusting a marker written for a *different* LoRA would serve the wrong model under the right id.
    """
    adapters = adapters_of(recipe)

    if not adapters:
        return "noadapters"

    return "+".join(f"{a['repo'].split('/')[-1]}@{str(a.get('revision') or 'main')[:8]}" for a in adapters)


def ready_marker(recipe: dict[str, Any]) -> str:
    name = "-".join(
        [
            recipe["id"],
            recipe["revision"][:12],
            recipe.get("variant") or "default",
            str(recipe.get("quantization") or "none"),
            adapter_fingerprint(recipe),
        ]
    )

    # v3.152.1: a lip-sync recipe proved without its restorer is not ready once the owner turns sharpening on, so the
    # fetch runs again, downloads GFPGAN and proves the load with it — rather than the first request failing offline.
    if lipsync.is_lipsync(recipe) and lipsync.sharpens(recipe):
        name += "-sharpen"

    return os.path.join(hf_home(), ".inferhub-ready", name)


def is_ready(recipe: dict[str, Any]) -> bool:
    return os.path.exists(ready_marker(recipe))


def mark_ready(recipe: dict[str, Any]) -> None:
    marker = ready_marker(recipe)
    os.makedirs(os.path.dirname(marker), exist_ok=True)

    with open(marker, "w", encoding="utf-8") as handle:
        handle.write(f"{recipe['repo']}@{recipe['revision']}\n")


def prefetch_command(recipe: dict[str, Any]) -> str:
    if lipsync.is_lipsync(recipe):
        return "\n  ".join(
            f"huggingface-cli download {part['repo']} --revision {part['revision']} {' '.join(part['files'])}"
            for part in lipsync.components_of(recipe).values()
        )

    variant = recipe.get("variant")
    pattern = f' --include "*.{variant}.safetensors" "*.json" "*.txt" "*/*"' if variant else ""
    command = f"huggingface-cli download {recipe['repo']} --revision {recipe['revision']}{pattern}"

    # An adapter is a second repository and a second download. A pre-fetch command that named only
    # the base would look complete and leave the recipe unloadable, which is the worst shape an
    # instruction can have.
    for adapter in adapters_of(recipe):
        weight = f" {adapter['weightFile']}" if adapter.get("weightFile") else ""
        command += (
            f"\n  huggingface-cli download {adapter['repo']} "
            f"--revision {adapter.get('revision') or 'main'}{weight}"
        )

    return command


def fetch(recipe: dict[str, Any]) -> None:
    """
    Download and PROVE loadable. Never called from a generate request.

    Loading it here rather than only downloading is deliberate: it is the same call the next
    request makes, so "the prefetch succeeded" and "a request will work" cannot diverge. A pattern
    list handed to snapshot_download can be subtly wrong and would move the failure back into
    somebody's request, which is the whole bug this exists to fix.
    """
    if lipsync.is_lipsync(recipe):
        # Every component, the pinned digests, then the same construction a request makes (191 D2).
        where = lipsync.download(recipe, local_files_only=False)
        lipsync.verify(recipe, where)
        pipe = lipsync.MuseTalk(recipe, where, _device)
    else:
        pipe = _from_pretrained(recipe, local_files_only=False)

    del pipe

    free_vram()
    mark_ready(recipe)


def free_vram() -> None:
    import torch

    if _device == "cuda":
        torch.cuda.empty_cache()


# ---- loading -----------------------------------------------------------------------------------


def quantization_config(recipe: dict[str, Any]):
    """
    ``bitsandbytes`` nf4/int8 through ``diffusers``' native integration (phase-48 D6).

    ONE MECHANISM, DELIBERATELY. GGUF, Nunchaku and TensorRT are all faster on some model on some
    card, and each is a second thing to reason about when an image comes out worse than expected.
    One path means one answer to "why does this look like that".
    """
    mode = str(recipe.get("quantization") or "none").lower()

    if mode in ("", "none"):
        return None

    if mode not in ("nf4", "int8"):
        raise ToolError(
            f"'{recipe['id']}' asks for quantization '{mode}'; this worker does nf4, int8 or none",
            ERROR_INVALID_REQUEST,
        )

    import torch
    from diffusers import PipelineQuantizationConfig

    components = list(recipe.get("quantizeComponents") or ["transformer"])

    if mode == "nf4":
        backend = "bitsandbytes_4bit"
        kwargs = {
            "load_in_4bit": True,
            "bnb_4bit_quant_type": "nf4",
            "bnb_4bit_compute_dtype": dtype_of(recipe) if _device == "cuda" else torch.float32,
        }
    else:
        backend = "bitsandbytes_8bit"
        kwargs = {"load_in_8bit": True}

    return PipelineQuantizationConfig(
        quant_backend=backend,
        quant_kwargs=kwargs,
        components_to_quantize=components,
    )


def apply_adapters(pipe, recipe: dict[str, Any], local_files_only: bool) -> list[str]:
    """
    Stack the recipe's LoRAs onto a pipeline, replacing whatever was on it (phase-49 D1).

    ``unload_lora_weights`` first, unconditionally, because this is also the swap path: a base that
    is already resident under another id still carries that id's adapter, and loading a second one
    on top would silently produce a *blend* of two models under one name — a picture that is neither
    what was asked for nor obviously wrong.

    The names are the recipe's own, so ``set_adapters`` addresses exactly what was loaded. A LoRA
    whose keys do not match the base fails HERE, at load, which is why the prefetch does it too:
    finding that out inside somebody's request is the v3.14.0 failure with a different cause.
    """
    try:
        pipe.unload_lora_weights()
    except (AttributeError, ValueError):
        # A pipeline class with no LoRA support, or one with nothing loaded. Both are fine; a
        # recipe with adapters against a class that cannot take them fails loudly two lines down.
        pass

    adapters = adapters_of(recipe)

    if not adapters:
        return []

    names: list[str] = []
    scales: list[float] = []

    for index, adapter in enumerate(adapters):
        name = str(adapter.get("name") or f"adapter{index}")
        kwargs: dict[str, Any] = {"adapter_name": name, "local_files_only": local_files_only}

        if adapter.get("weightFile"):
            kwargs["weight_name"] = adapter["weightFile"]

        if adapter.get("revision"):
            kwargs["revision"] = adapter["revision"]

        pipe.load_lora_weights(adapter["repo"], **kwargs)
        names.append(name)
        scales.append(float(adapter.get("scale", 1.0)))

    pipe.set_adapters(names, adapter_weights=scales)
    log(f"{recipe['id']}: adapters {', '.join(f'{n}@{s}' for n, s in zip(names, scales))}")
    return names


def base_key(recipe: dict[str, Any]) -> tuple:
    """
    What two recipes must share for one's loaded pipeline to be reusable for the other: the same
    weights, at the same revision, quantized and cast the same way. Everything a LoRA sits on top of.
    """
    return (
        recipe["repo"],
        recipe["revision"],
        str(recipe.get("variant") or ""),
        str(recipe.get("dtype") or ""),
        str(recipe.get("quantization") or "none"),
    )


def _from_pretrained(recipe: dict[str, Any], local_files_only: bool):
    """The one place a pipeline is constructed, so serving and prefetching cannot drift apart."""
    cls = pipeline_class(recipe.get("pipeline", "AutoPipelineForText2Image"))

    kwargs: dict[str, Any] = {
        "revision": recipe["revision"],
        "torch_dtype": dtype_of(recipe),
        "local_files_only": local_files_only,
    }

    if recipe.get("variant"):
        kwargs["variant"] = recipe["variant"]

    # Phase 121: a recipe the node wrote for a repository it did not choose loads safetensors only — a pickled .bin
    # can run code when it is unpickled, and diffusers would otherwise fall back to one.
    if recipe.get("useSafetensors"):
        kwargs["use_safetensors"] = True

    # THE VAE IS LOADED SEPARATELY AND AT ITS OWN DTYPE (phase-57 D4). Wan's example does exactly
    # this — AutoencoderKLWan at float32 under a bfloat16 transformer — and a uniform bf16 load is
    # NOT an error: it is the difference between a video and noise, discovered four minutes into a
    # job. The class is named by the recipe rather than inferred, because inferring which VAE a repo
    # wants is phase-29 D5's capability registry by the back door.
    if recipe.get("vaeClass") and recipe.get("vaeDtype"):
        vae_cls = getattr(__import__("diffusers"), str(recipe["vaeClass"]), None)

        if vae_cls is None:
            raise ToolError(
                f"diffusers has no VAE class '{recipe['vaeClass']}'", ERROR_INVALID_REQUEST
            )

        kwargs["vae"] = vae_cls.from_pretrained(
            recipe["repo"],
            subfolder="vae",
            revision=recipe["revision"],
            torch_dtype=named_dtype(recipe["vaeDtype"]),
            local_files_only=local_files_only,
            **({"use_safetensors": True} if recipe.get("useSafetensors") else {}),
        )

    quantization = quantization_config(recipe)

    if quantization is not None:
        kwargs["quantization_config"] = quantization

    # A safety checker that returns a BLACK IMAGE on a positive is disqualifying: the operator gets
    # a bug report rather than a policy signal, and the failure is indistinguishable from a broken
    # VAE, a bad seed or an OOM. Phase-46 D8 — this box generates what it is asked to generate and
    # the policy is the operator's. Not every pipeline class accepts these two (SDXL does not).
    pipe = None

    try:
        pipe = cls.from_pretrained(
            recipe["repo"], safety_checker=None, requires_safety_checker=False, **kwargs
        )
    except TypeError:
        pass
    except ValueError as error:
        if "variant" not in str(error) or not recipe.get("variant"):
            raise

        # The repo has no such variant. Fall back to the default files LOUDLY — silently doubling
        # somebody's download is exactly the class of thing v3.14.1 exists to stop.
        log(
            f"{recipe['id']}: '{recipe['repo']}' has no '{recipe['variant']}' variant; falling back "
            f"to the default weights, which are roughly twice the size. Remove \"variant\" from the "
            f"recipe to silence this."
        )
        kwargs.pop("variant")
        recipe.pop("variant", None)

    if pipe is None:
        pipe = cls.from_pretrained(recipe["repo"], **kwargs)

    # Adapters here rather than at the call sites: this is the one place a pipeline is constructed,
    # so the prefetch downloads and PROVES the LoRA exactly as a request will load it. A recipe
    # whose adapter is missing or mismatched is never declared, rather than failing on first use.
    apply_adapters(pipe, recipe, local_files_only)

    # flow_shift IS A SCHEDULER SETTING, not a call argument (phase-57 D4) — passing it to __call__
    # is a TypeError. It is applied only when the recipe names one: this model's own repo already
    # ships flow_shift: 3.0 (the 480p value) in scheduler_config.json, so the declaration matches
    # what is checked in and the mechanism exists for the 720p entry phase 58 will add, where 5.0 is
    # wanted and the repo may not say so.
    if recipe.get("schedulerFlowShift") is not None:
        pipe.scheduler = type(pipe.scheduler).from_config(
            pipe.scheduler.config, flow_shift=float(recipe["schedulerFlowShift"])
        )

    if recipe.get("vaeTiling"):
        enable_vae_tiling(pipe, recipe)

    return pipe


def enable_vae_tiling(pipe, recipe: dict[str, Any]) -> None:
    """
    Decode the frames in tiles (phase-58 D5).

    **A video job's peak allocation is at decode, not at denoise**, and it lands after all the
    expensive minutes: the loop holds a latent, and the VAE then materialises every frame at full
    resolution at once. Both `AutoencoderKLWan` and `AutoencoderKLCogVideoX` expose `enable_tiling`
    in the pinned wheel, and CogVideoX's own example pairs it with `enable_slicing`, so both are
    asked for and each is skipped where the class has no such method.

    **It is asked for per recipe rather than always on**, because tiling trades a quality risk — the
    seams between tiles, the second kind of seam this project would then own — and that trade belongs
    to whoever wrote the recipe. A failure here is logged and not fatal: a pipeline that decodes in
    one piece still produces the clip, and losing the job over the optimisation would be worse than
    the OOM it is trying to avoid being possible.
    """
    vae = getattr(pipe, "vae", None)

    if vae is None:
        log(f"{recipe['id']}: vaeTiling is set but this pipeline has no VAE — ignored")
        return

    for method in ("enable_tiling", "enable_slicing"):
        call = getattr(vae, method, None)

        if call is None:
            continue

        try:
            call()
        except Exception as error:  # noqa: BLE001 - an optimisation must not fail a load
            log(f"{recipe['id']}: {method}() failed ({error}); decoding in one piece instead")


def evict_for(identifier: str) -> list[str]:
    """
    Make room for one more resident, least-recently-used first.

    Freed BEFORE the next allocation rather than after it: otherwise the peak is both models at
    once and the box goes out of memory on the swap rather than on the load, which is a much harder
    failure to read.
    """
    evicted: list[str] = []
    limit = resident_limit()

    with _loaded_lock:
        while len(_loaded) >= limit and _loaded:
            oldest = next(iter(_loaded))

            if oldest == identifier:
                break

            log(f"unloading {oldest} to make room for {identifier}")
            del _loaded[oldest]
            _base_of.pop(oldest, None)
            evicted.append(oldest)

    if evicted:
        free_vram()

    return evicted


def donor_for(recipe: dict[str, Any]) -> str | None:
    """
    A resident recipe whose pipeline this one can take over: same base, different adapters.

    Least-recently-used first, so a swap costs whichever resident was least likely to be asked for
    next — the same order `evict_for` would have chosen anyway, which is the point: this is an
    eviction that happens to be cheap, not an extra one.
    """
    wanted = base_key(recipe)

    with _loaded_lock:
        for identifier in _loaded:
            if identifier != recipe["id"] and _base_of.get(identifier) == wanted:
                return identifier

    return None


def load(recipe: dict[str, Any], accepted: set[str]) -> tuple[Any, float, list[str]]:
    """Returns (pipeline, load milliseconds, evicted recipe ids)."""
    identifier = recipe["id"]

    # Defence in depth (phase-48 D5). The node refuses to declare an unlicensed recipe and the hub
    # therefore never routes at one; this is the second lock, on the process that would actually
    # download and run the weights. A solo caller naming the recipe directly hits it here.
    if not is_licensed(recipe, accepted):
        raise ToolError(
            f"'{identifier}' is licensed under '{licence_id(recipe)}', which is not permissive. "
            f"This node has not accepted it: add \"{licence_id(recipe)}\" to "
            f"Tools:Image:AcceptedLicenses if you have read it "
            f"({licence_of(recipe).get('url') or 'see the model repository'}).",
            ERROR_MODEL_UNAVAILABLE,
        )

    with _loaded_lock:
        if identifier in _loaded:
            # Touch it: the residency map is ordered least-recently-used first, and dict insertion
            # order is what makes that true without a second structure.
            pipe = _loaded.pop(identifier)
            _loaded[identifier] = pipe
            return pipe, 0.0, []

    if not is_ready(recipe):
        # Not reachable through routing — an unready recipe is not declared — but a solo caller can
        # race a fetch that is still running, and the honest answer is immediate rather than a
        # request that quietly turns into a 20 GB download.
        raise ToolError(
            f"'{identifier}' is not ready on this node: its weights are still being fetched, or "
            "this node may not fetch them (Tools:AllowModelDownload). Pull them from the hub with "
            "POST /api/admin/nodes/{nodeId}/tools/diffusion/models/"
            f"{identifier}/pull, or pre-fetch them with:\n  {prefetch_command(recipe)}",
            ERROR_MODEL_UNAVAILABLE,
        )

    # THE ADAPTER SWAP (phase-49 D1). `qwen-image` and `qwen-360` are one 20B base and one 378 MB
    # LoRA; reloading the base to change the LoRA is 40-90 s of the caller's time to move half a
    # gigabyte. Tried first, and it is only ever an optimisation: any failure falls through to the
    # full load below, having thrown away a pipeline whose adapter state is now unknown.
    if (donor := donor_for(recipe)) is not None:
        started = time.monotonic()

        with _loaded_lock:
            pipe = _loaded.pop(donor, None)
            _base_of.pop(donor, None)

        if pipe is not None:
            try:
                apply_adapters(pipe, recipe, local_files_only=True)
                elapsed = (time.monotonic() - started) * 1000.0

                with _loaded_lock:
                    _loaded[identifier] = pipe
                    _base_of[identifier] = base_key(recipe)

                log(f"{identifier} is ready on {_device} ({elapsed / 1000:.1f}s, adapter swap from {donor})")
                return pipe, elapsed, [donor]
            except Exception as error:  # noqa: BLE001 - an optimisation must never fail a request
                log(f"could not swap adapters {donor} -> {identifier} ({error}); loading from scratch")
                del pipe
                free_vram()

    evicted = evict_for(identifier)

    log(
        f"loading {identifier} ({recipe['repo']}@{recipe['revision'][:12]}, "
        f"{recipe.get('quantization') or 'none'}) on {_device}"
    )

    started = time.monotonic()

    try:
        # local_files_only: the marker says these are here, so a request must never reach the
        # network. If the marker is wrong, this fails in milliseconds with a clear message instead
        # of spending the request's whole deadline on a download.
        if lipsync.is_lipsync(recipe):
            pipe = lipsync.MuseTalk(recipe, lipsync.download(recipe, local_files_only=True), _device)
        else:
            pipe = _from_pretrained(recipe, local_files_only=True)
    except Exception as error:  # noqa: BLE001
        raise ToolError(
            f"'{identifier}' is marked ready but did not load: {error}",
            ERROR_MODEL_UNAVAILABLE,
        ) from error

    if lipsync.is_lipsync(recipe):
        # Already on the device it will run on; none of a diffusers pipeline's placement applies.
        elapsed = (time.monotonic() - started) * 1000.0

        with _loaded_lock:
            _loaded[identifier] = pipe
            _base_of[identifier] = base_key(recipe)

        sharpened = f", sharpened at {pipe.strength:g}" if getattr(pipe, "strength", 0) else ""
        log(f"{identifier} is ready on {_device} ({elapsed / 1000:.1f}s{sharpened})")
        return pipe, elapsed, evicted

    # Phase 188, D5: `cpuOffload` is the second declared exception to resident weights (41 D4 / 48 D2).
    # Kandinsky 6's 16.6 GB text encoder and its 6.4 GB transformer do not fit a 24 GB card together,
    # nor do Wan 2.2's UMT5 and its 5B transformer at 720p; the encoder runs once per clip, so moving it
    # off the card after the prompt costs seconds and saves the clip.
    offload = bool(recipe.get("cpuOffload")) and _device == "cuda"

    if quantization_config(recipe) is None and not offload:
        pipe = pipe.to(_device)
    elif _device == "cuda":
        # A bitsandbytes-quantized module is already placed and cannot be cast or moved wholesale;
        # `enable_model_cpu_offload` is the documented path and is also what keeps a 20B transformer
        # and an 8.3B text encoder from needing to be resident at the same instant.
        pipe.enable_model_cpu_offload()

    pipe.set_progress_bar_config(disable=True)

    elapsed = (time.monotonic() - started) * 1000.0

    with _loaded_lock:
        _loaded[identifier] = pipe
        _base_of[identifier] = base_key(recipe)

    log(f"{identifier} is ready on {_device} ({elapsed / 1000:.1f}s)")
    return pipe, elapsed, evicted


def unload_all(reason: str) -> None:
    """
    The ``idle`` hint (phase-48 D3), honoured by the worker rather than by the node.

    The node knows nothing about torch, and a node-side unload would be the node reaching into a
    tool's internals — phase-41 D1's line. What the node knows is that nobody has asked this pool
    for anything in ``idleTimeoutSeconds``; what to do about that is the worker's business. A warm
    process with no weights reloads in ~40 s; a cold one costs that plus the interpreter and the
    import of torch, which is not free.
    """
    with _loaded_lock:
        if not _loaded:
            return

        names = ", ".join(_loaded)
        _loaded.clear()
        _base_of.clear()

    free_vram()
    log(f"freed VRAM held by {names} ({reason})")


# ---- requests ----------------------------------------------------------------------------------


EQUIRECTANGULAR = "equirectangular"


def projection_of(recipe: dict[str, Any]) -> str:
    """
    ``flat`` unless the recipe says otherwise (phase-49 D4). Declared, never inferred from a shape:
    a 2:1 landscape photograph is not a panorama and there is no way to tell from the pixels.
    """
    return str(recipe.get("projection") or "flat").strip().lower() or "flat"


GENERATE = "generate"
EDIT = "edit"
VARIATION = "variation"

# Phase 188, D2: a clip that starts from a picture. An operation of the `video` kind, not a kind of its
# own — a picture is an input, and 189's `video-edit` is a kind because a *clip* goes in.
ANIMATE = "animate"

# Phase 189, D1: a clip goes in. The three operations of the `video-edit` kind; the route and the mask choose.
RESTYLE = "restyle"
INPAINT = "inpaint"
EXTEND = "extend"
VIDEO_EDIT_OPERATIONS = (RESTYLE, INPAINT, EXTEND)
KIND_VIDEO_EDIT = "video-edit"


def operations_of(recipe: dict[str, Any]) -> list[str]:
    """
    What a recipe can be asked to do (phase-50 D1). Absent means ``["generate"]``.

    The default is what every recipe written before v3.18 means, so a catalogue that predates this
    release keeps declaring exactly what it declared. An unknown operation is dropped rather than
    fatal: a recipe written for a newer worker should degrade to the operations this one has, in the
    same way a node running a capability an older hub never heard of simply is not routed for it.
    """
    declared = recipe.get("operations")

    if not isinstance(declared, list):
        return [GENERATE]

    known = [str(entry).strip().lower() for entry in declared if isinstance(entry, str)]
    return [
        operation
        for operation in (GENERATE, EDIT, VARIATION, ANIMATE, *VIDEO_EDIT_OPERATIONS)
        if operation in known
    ] or [GENERATE]


def resolve_size(
    recipe: dict[str, Any],
    payload: dict[str, Any],
    fallback: tuple[int, int] | None = None,
) -> tuple[int, int]:
    """
    The output geometry, against the recipe's aspect buckets.

    ``fallback`` is the input image's own size on an edit: a caller who sends a 1024x1024 photograph
    and names no ``size`` means "this size", and inventing the recipe's default would silently
    rescale their picture. It is still checked against the buckets — an edit at a size the model was
    not trained on produces the same duplicated limbs a generation does, and finding that out from
    the picture is what this refusal exists to prevent.
    """
    sizes = recipe.get("sizes") or []
    default = (recipe.get("defaults") or {}).get("size")

    width = payload.get("width")
    height = payload.get("height")

    if width is None or height is None:
        if fallback is not None:
            width, height = fallback
        elif default:
            width, height = (int(part) for part in str(default).lower().split("x"))
        else:
            raise ToolError(f"'{recipe['id']}' has no default size and none was given", ERROR_INVALID_REQUEST)

    asked = f"{width}x{height}"

    if sizes and asked not in sizes:
        # THE REASON MATTERS, NOT ONLY THE LIST (phase-49 D3). A wrong size on a flat recipe gives
        # you duplicated limbs, which reads as "this model is bad"; a non-2:1 size on an
        # equirectangular one gives you a picture that looks perfectly fine and wraps wrongly, and
        # the person who finds out is wearing a headset three days later. Say which failure this is.
        if projection_of(recipe) == EQUIRECTANGULAR:
            raise ToolError(
                f"this recipe renders 360-degree equirectangular panoramas, which are always 2:1 "
                f"(360 degrees of longitude over 180 of latitude), so it cannot render {asked}. "
                f"It was trained on: {', '.join(sizes)}. A non-2:1 render does not fail — it wraps "
                f"wrongly in a viewer, which is why this is refused rather than attempted.",
                ERROR_INVALID_REQUEST,
            )

        raise ToolError(
            f"this recipe cannot render {asked}. It was trained on: {', '.join(sizes)}",
            ERROR_INVALID_REQUEST,
        )

    return int(width), int(height)


def apply_trigger(recipe: dict[str, Any], prompt: str) -> tuple[str, bool, str | None]:
    """
    Append the recipe's trigger phrase when it is not already there (phase-49 D2).

    Three options were on the table and two were rejected. SILENTLY REWRITING the prompt is out —
    this repository's most-repeated sentence is that nothing is silently substituted, and a prompt
    is the user's own words. REFUSING a prompt without the trigger is out too: it is pedantry about
    a model whose entire purpose is one thing, and it makes the first request everybody sends a 400.
    So: append when absent, and SAY SO in the response, with the phrase that was added.

    ``autoTrigger: false`` turns it off. The reported flag is present either way, so a client never
    has to infer whether anything happened to its own prompt.
    """
    trigger = str(recipe.get("trigger") or "").strip()

    if not trigger:
        return prompt, False, None

    if recipe.get("autoTrigger") is False or trigger.lower() in prompt.lower():
        return prompt, False, trigger

    return f"{prompt}, {trigger}", True, trigger


def seam_delta(image) -> float | None:
    """
    How far an equirectangular image's left edge is from its right edge, 0-1 (phase-49 D5).

    Mean absolute difference between the first and last columns — which are ADJACENT once the image
    is wrapped onto a sphere — over 255. It is a couple of numpy operations on an array the VAE has
    already produced, which is the whole reason it can be unconditional: a metric that cost a second
    per image would be a flag, and a flag nobody sets is a metric nobody has.

    Returns None rather than raising if anything about the array is unexpected. A measurement that
    could fail a two-minute job would be worse than no measurement.
    """
    try:
        import numpy

        pixels = numpy.asarray(image.convert("RGB"), dtype=numpy.float32)

        if pixels.ndim != 3 or pixels.shape[1] < 2:
            return None

        return float(numpy.abs(pixels[:, 0, :] - pixels[:, -1, :]).mean() / 255.0)
    except Exception:  # noqa: BLE001 - see above
        return None


# How wide the join is worked over, as a fraction of the image's width, and why it is a constant
# rather than a knob. The band has to be wide enough that a correction spread across it is below the
# eye's threshold for a gradient (a few percent of the width is several tens of pixels at any size
# this catalogue renders) and narrow enough that the correction never reaches the middle of the
# picture, where nothing is wrong. A caller who could set it would be tuning a number whose right
# value depends on content they can see and this worker cannot.
SEAM_BLEND_BAND = 0.02

# The inpainting band is wider, because a diffusion pass needs context on both sides of what it is
# repainting: a two-pixel ribbon of mask produces two pixels of new content and a hard edge where it
# meets the old.
SEAM_DIFFUSE_BAND = 0.06

# How far the repair pass moves away from the picture it is repairing. Low on purpose: this is a
# join being closed, not a region being reimagined, and a high strength repaints the band into
# something that no longer matches either side.
SEAM_DIFFUSE_STRENGTH = 0.4


def seam_band(width: int, fraction: float) -> int:
    """Half the worked-over region, in columns. Zero when the image is too narrow to have one."""
    return max(0, min(int(width * fraction), width // 4))


def seam_blend(image):
    """
    Close the join by feathering the discontinuity across a narrow band. numpy, milliseconds, no VRAM.

    The two columns the metric compares are ADJACENT once the image is wrapped onto a sphere, so the
    jump between them is halved and each half is ramped back to zero over ``SEAM_BLEND_BAND``: the
    left edge rises to meet the right, the right falls to meet the left, and both reach exactly the
    midpoint at the join. The extreme columns therefore match by construction, which is why this
    mechanism essentially cannot make the number worse — D4's discard is a guard here and is
    load-bearing for ``diffuse``.

    WHAT IT DOES NOT DO, and the docs say so in these words: it closes a TONAL discontinuity, not a
    STRUCTURAL one. A seam that cuts through a doorway comes back with no visible step in brightness
    and the doorway still not lining up. That is what ``diffuse`` is for.
    """
    try:
        import numpy
        from PIL import Image

        pixels = numpy.asarray(image.convert("RGB"), dtype=numpy.float32)

        if pixels.ndim != 3 or pixels.shape[1] < 2:
            return None

        band = seam_band(pixels.shape[1], SEAM_BLEND_BAND)

        if band < 1:
            return None

        half = (pixels[:, -1, :] - pixels[:, 0, :]) / 2.0
        # 1 at the join, exactly 0 at the far side of the band — so the correction stops rather
        # than being truncated, which would leave a second (much smaller) step where it ended.
        ramp = numpy.linspace(1.0, 0.0, band, dtype=numpy.float32)
        correction = half[:, None, :] * ramp[None, :, None]

        pixels[:, :band, :] += correction
        pixels[:, -band:, :] -= correction[:, ::-1, :]

        return Image.fromarray(numpy.clip(pixels, 0.0, 255.0).astype(numpy.uint8))
    except Exception as error:  # noqa: BLE001
        log(f"seam blend failed ({type(error).__name__}); keeping the original")
        return None


def seam_diffuse_steps(steps: int) -> int:
    """
    What the repair pass will actually run, known BEFORE the first progress frame (phase-55 D6).

    ``diffusers`` enters an inpainting schedule at ``int(steps * strength)``, so this is the same
    arithmetic phase-50 D3 already meters an edit by — and it has to be computable in advance,
    because a bar that reaches 100% and then starts again is a bar that has lied once.
    """
    return max(1, int(steps * SEAM_DIFFUSE_STRENGTH))


def seam_diffuse(request, recipe, pipe, image, *, prompt, negative, guidance, generator, steps, on_step):
    """
    Upstream's roll-and-inpaint: put the join in the middle of the picture and repaint a band of it.

    A real second pass over the same resident components — ``from_pipe`` reuses the transformer, the
    VAE and the text encoders (phase-50 D1), so it costs steps and no extra VRAM. The roll is what
    makes it possible at all: an inpainting pipeline has no idea the image wraps, and the only way to
    give it both sides of the join at once is to move the join to where it can see it.

    A pipeline family diffusers cannot re-derive fails HERE, naming the class — ``diffuse`` is never
    quietly served as ``blend`` (phase-55 D3).
    """
    import numpy
    from PIL import Image

    inpaint = derived_pipeline(pipe, recipe, inpaint=True)

    width, height = image.size
    shift = width // 2
    band = seam_band(width, SEAM_DIFFUSE_BAND)

    if band < 1:
        return None

    rolled = Image.fromarray(numpy.roll(numpy.asarray(image.convert("RGB")), shift, axis=1))

    mask = numpy.zeros((height, width), dtype=numpy.uint8)
    mask[:, shift - band:shift + band] = 255

    arguments: dict[str, Any] = {
        "prompt": prompt,
        "image": rolled,
        "mask_image": Image.fromarray(mask),
        "strength": SEAM_DIFFUSE_STRENGTH,
        "num_inference_steps": steps,
        str(recipe.get("guidanceParameter") or "guidance_scale"): guidance,
        "generator": generator,
        "callback_on_step_end": on_step,
    }

    if negative:
        arguments["negative_prompt"] = negative

    try:
        result = inpaint(**arguments)
    except TypeError as error:
        # The same retry run_batch makes: the progress bar is optional, the negative prompt is not.
        result = inpaint(**without_unsupported(error, arguments))

    return Image.fromarray(numpy.roll(numpy.asarray(result.images[0].convert("RGB")), -shift, axis=1))


def resolve_seam_repair(recipe: dict[str, Any], payload: dict[str, Any]) -> str | None:
    """
    What this request asked for, checked against what the operator permits (phase-55 D1).

    Three refusals, all of them ``invalid_request`` and all of them naming what to change. Nothing
    here silently degrades to a cheaper mechanism or to nothing at all: a repair that is not the one
    you asked for is the "documented feature that does not work" phase 40 refuses by name.
    """
    asked = str(payload.get("seam_repair") or "").strip().lower()

    if not asked or asked == SEAM_REPAIR_OFF:
        return None

    if asked not in SEAM_REPAIR_MECHANISMS:
        raise ToolError(
            f"seam repair '{asked}' is not a mechanism. Use "
            f"'{SEAM_REPAIR_BLEND}' (a wrapped feather across the join: milliseconds, no steps) or "
            f"'{SEAM_REPAIR_DIFFUSE}' (an inpainting pass over the join: slower, billed as steps).",
            ERROR_INVALID_REQUEST,
        )

    if projection_of(recipe) != EQUIRECTANGULAR:
        raise ToolError(
            f"'{recipe['id']}' renders {projection_of(recipe)} images, which do not wrap and "
            "therefore have no seam to repair.",
            ERROR_INVALID_REQUEST,
        )

    permitted = seam_repair_ceiling()

    if permitted == SEAM_REPAIR_ANY or permitted == asked:
        return asked

    raise ToolError(
        f"seam repair '{asked}' is not permitted on this node: Tools:Image:SeamRepair is "
        f"'{permitted}'. Set it to '{asked}' or to '{SEAM_REPAIR_ANY}' on the node that serves "
        f"'{recipe['id']}'.",
        ERROR_INVALID_REQUEST,
    )


def repair_seam(image, mechanism: str | None, run) -> tuple[Any, dict[str, Any]]:
    """
    Measure, repair, measure again — and keep the original if the number did not fall (phase-55 D4).

    A repair pass that quietly made the seam worse is the one outcome nobody would ever go looking
    for, so the mechanism is reported either way and both numbers ride on the result. ``seamDelta``
    is always the CURRENT image's, so a client that has never heard of this phase reads the field it
    already knew and gets a true answer about the bytes it was handed.
    """
    before = seam_delta(image)

    if before is None:
        return image, {}

    if mechanism is None:
        return image, {"seamDelta": round(before, 5)}

    repaired = run()
    after = seam_delta(repaired) if repaired is not None else None

    if repaired is None or after is None or after >= before:
        log(f"seam repair '{mechanism}' did not lower {before:.5f}; keeping the original")
        return image, {
            "seamDelta": round(before, 5),
            "seamDeltaBefore": round(before, 5),
            "seamRepair": mechanism,
        }

    return repaired, {
        "seamDelta": round(after, 5),
        "seamDeltaBefore": round(before, 5),
        "seamRepair": mechanism,
    }


# ---- cubemap re-projection (phase 88) ----------------------------------------------------------

REPROJECT_OFF = "off"
REPROJECT_CUBEMAP = "cubemap"

# What a re-projected image declares itself to be. ImageProjections.Cubemap on the C# side.
CUBEMAP = "cubemap"

# The OpenGL cube-map face order (GL_TEXTURE_CUBE_MAP_POSITIVE_X + 0..5), which is also the order
# three.js, Babylon, KTX and DDS use. Left to right in the strip.
CUBEMAP_FACES = ("px", "nx", "py", "ny", "pz", "nz")


def resolve_negative(recipe: dict[str, Any], payload: dict[str, Any], guidance: float) -> str | None:
    """
    The caller's negative prompt, or a refusal before anything loads (phase-91 D2).

    A negative prompt only acts through classifier-free guidance, and a pipeline that is not running
    it ignores the argument **without saying so**. Two cases, both measured on the pinned wheel:

    * The recipe says the model has no negative prompt at all (``"negativePrompt": false``). An LCM
      distils guidance into the UNet and its ``__call__`` swallows the argument through
      ``**kwargs``; FLUX.1-schnell is guidance-distilled and only uses one under ``true_cfg_scale``,
      which its recipe never sets.
    * The request's guidance is 1 or less. Every other pipeline in the catalogue gates its
      unconditional pass on ``guidance > 1`` (``do_classifier_free_guidance``, or
      ``true_cfg_scale > 1`` for Qwen) — so ``sdxl-turbo`` at its default 0.0 drops it.

    Ignoring it hands back a picture of exactly what the caller said they did not want, with a 200
    on it. The refusal names the recipe and what would make it act.
    """
    negative = payload.get("negative_prompt") or None

    if not negative:
        return None

    if recipe.get("negativePrompt") is False:
        raise ToolError(
            f"'{recipe['id']}' cannot take a negative_prompt: its pipeline "
            f"({recipe.get('pipeline')}) has no unconditional pass to steer away from, and would "
            "ignore it. Send the request without one, or use a recipe that takes it.",
            ERROR_INVALID_REQUEST,
        )

    if guidance <= 1:
        raise ToolError(
            f"a negative_prompt only acts when guidance is above 1, and this request's guidance is "
            f"{guidance:g} ('{recipe['id']}' defaults to "
            f"{(recipe.get('defaults') or {}).get('guidance', 5.0):g}). Raise guidance or drop the "
            "negative prompt; it would otherwise be ignored.",
            ERROR_INVALID_REQUEST,
        )

    return negative


def without_unsupported(error: TypeError, arguments: dict[str, Any]) -> dict[str, Any]:
    """
    Drop the progress callback a pipeline does not take; never the negative prompt.

    Before phase 91 both were dropped on the same retry, which made a negative prompt a pipeline
    could not honour disappear with nothing but a log line to say so. The progress bar is optional;
    what the caller asked the picture not to contain is not.
    """
    if "negative_prompt" in str(error) and "negative_prompt" in arguments:
        raise ToolError(
            f"this model's pipeline does not take a negative_prompt ({error}). Send the request "
            "without one.",
            ERROR_INVALID_REQUEST,
        )

    if "callback_on_step_end" not in str(error):
        raise error

    retry = dict(arguments)
    retry.pop("callback_on_step_end", None)
    return retry


def resolve_reproject(recipe: dict[str, Any], payload: dict[str, Any]) -> str | None:
    """
    Whether this request asked for a cubemap, refused before a single step runs (phase-88 D1).

    The edge already refuses an unknown value, so the first refusal is for a caller that reached
    this worker some other way. The second is the one that matters: a flat picture is not a sphere,
    and resampling one onto a cube produces something that looks like a cubemap and is not.
    """
    asked = str(payload.get("reproject") or "").strip().lower()

    if not asked or asked == REPROJECT_OFF:
        return None

    if asked != REPROJECT_CUBEMAP:
        raise ToolError(
            f"reprojection '{asked}' is not one this worker knows. Use '{REPROJECT_CUBEMAP}' "
            "(six square faces in one strip, +X -X +Y -Y +Z -Z).",
            ERROR_INVALID_REQUEST,
        )

    if projection_of(recipe) != EQUIRECTANGULAR:
        raise ToolError(
            f"'{recipe['id']}' renders {projection_of(recipe)} images, which are not 360-degree "
            "panoramas and therefore cannot be cut into a cubemap.",
            ERROR_INVALID_REQUEST,
        )

    return asked


def cubemap_directions(edge: int):
    """
    The unit view direction through the centre of every pixel of every face, shape (6, edge, edge, 3).

    Straight from the OpenGL cube-map table (GL 4.6 section 8.13, table 8.19), inverted: that table
    maps a direction to (face, sc, tc), and this maps each face's (sc, tc) back to the direction.
    ``sc`` runs left to right across a face and ``tc`` top to bottom, both -1..1, and the first row
    of the PNG is ``t = 0``, which is how every cube-map loader uploads it. The table is the one place
    the convention is written down rather than implied by some viewer's behaviour (phase-88 D2).
    """
    import numpy

    centres = (numpy.arange(edge, dtype=numpy.float32) + 0.5) / edge * 2.0 - 1.0
    sc, tc = numpy.meshgrid(centres, centres)
    one = numpy.ones_like(sc)

    faces = [
        (one, -tc, -sc),    # +X: sc = -rz, tc = -ry
        (-one, -tc, sc),    # -X: sc = +rz, tc = -ry
        (sc, one, tc),      # +Y: sc = +rx, tc = +rz
        (sc, -one, -tc),    # -Y: sc = +rx, tc = -rz
        (sc, -tc, one),     # +Z: sc = +rx, tc = -ry
        (-sc, -tc, -one),   # -Z: sc = -rx, tc = -ry
    ]

    directions = numpy.stack([numpy.stack(face, axis=-1) for face in faces])

    return directions / numpy.linalg.norm(directions, axis=-1, keepdims=True)


def equirect_to_cubemap(image):
    """
    Cut an equirectangular panorama into six square faces in one horizontal strip (phase-88 D2).

    Each face is ``width / 4`` on a side, which keeps the equator's angular resolution: the panorama
    has ``width`` pixels per 360 degrees and a face spans 90. The longitude origin is three.js'
    ``equirectUv`` (``u = atan2(z, x) / 2pi + 0.5``), so the panorama's centre column faces +X and
    its join lands exactly on the vertical centre line of -X. Bilinear, wrapping across the join
    horizontally and clamping at the poles vertically.

    numpy on an array the VAE already produced: about a second of CPU at 2048x1024 (0.7-1.4 s measured
    on a busy box, beside a render measured in minutes), no VRAM, no steps. Returns None rather
    than raising if anything about the input is unexpected, and the caller keeps the panorama and
    says so (D5). Failing a two-minute job on its last line would be 49 D5's mistake.
    """
    try:
        import numpy
        from PIL import Image

        pixels = numpy.asarray(image.convert("RGB"), dtype=numpy.float32)

        if pixels.ndim != 3:
            return None

        height, width = pixels.shape[0], pixels.shape[1]
        edge = width // 4

        if edge < 1 or width != height * 2:
            return None

        directions = cubemap_directions(edge)
        x, y, z = directions[..., 0], directions[..., 1], directions[..., 2]

        # Continuous pixel coordinates, pixel centres at integers.
        u = (numpy.arctan2(z, x) / (2.0 * numpy.pi) + 0.5) * width - 0.5
        v = (0.5 - numpy.arcsin(numpy.clip(y, -1.0, 1.0)) / numpy.pi) * height - 0.5

        u0 = numpy.floor(u)
        v0 = numpy.floor(v)
        fu = (u - u0)[..., None]
        fv = (v - v0)[..., None]

        # Longitude wraps: the column left of 0 is the last one, which is the whole point of a 360.
        x0 = numpy.mod(u0.astype(numpy.int64), width)
        x1 = numpy.mod(x0 + 1, width)

        # Latitude does not: above the top row is still the top row.
        y0 = numpy.clip(v0.astype(numpy.int64), 0, height - 1)
        y1 = numpy.clip(v0.astype(numpy.int64) + 1, 0, height - 1)

        top = pixels[y0, x0] * (1.0 - fu) + pixels[y0, x1] * fu
        bottom = pixels[y1, x0] * (1.0 - fu) + pixels[y1, x1] * fu
        faces = top * (1.0 - fv) + bottom * fv

        # (6, edge, edge, 3) -> (edge, 6 * edge, 3), faces left to right in CUBEMAP_FACES order.
        strip = numpy.concatenate(list(faces), axis=1)

        return Image.fromarray(numpy.clip(numpy.rint(strip), 0.0, 255.0).astype(numpy.uint8))
    except Exception as error:  # noqa: BLE001 - see above
        log(f"cubemap reprojection failed ({type(error).__name__}); keeping the panorama")
        return None


def batch_projection(recipe: dict[str, Any], images: list[dict[str, Any]]) -> str:
    """
    The request-level ``projection``: what every image in the batch is, or the recipe's own.

    Per image is the truth (49 D4). This is the fallback a reader uses when an image says nothing,
    so it may only claim ``cubemap`` when every image is one. A batch where one reprojection failed
    (D5) falls back to what the recipe renders.
    """
    declared = {str(image.get("projection") or "") for image in images}

    if len(declared) == 1 and "" not in declared:
        return declared.pop()

    return projection_of(recipe)


def resident() -> list[str]:
    with _loaded_lock:
        return list(_loaded)


def handle(request: Request):
    """
    One entry point, dispatched on ``op``. Absent means ``generate``, which is what every request
    made before v3.18 carries; ``edit`` and ``variation`` arrive from the phase-50 client routes,
    and ``pull`` and ``delete`` only from the node's model-command path (phase-48 D4).
    """
    op = str((request.payload or {}).get("op") or GENERATE).lower()

    if op == GENERATE:
        return generate(request)

    if op in (EDIT, VARIATION):
        return edit(request, op)

    if op == MEDIA_VIDEO:
        return generate_video(request)

    if op == KIND_VIDEO_EDIT:
        return edit_video(request)

    if op == lipsync.KIND_LIPSYNC:
        return lip_sync(request)

    if op == "pull":
        return pull(request)

    if op == "delete":
        return delete(request)

    raise ToolError(
        f"unknown op '{op}'; this tool does generate, video, video-edit, lipsync, edit, variation, pull and delete",
        ERROR_INVALID_REQUEST,
    )


def recipe_for(request: Request) -> tuple[dict[str, Any], dict[str, dict[str, Any]]]:
    recipes = load_recipes()
    recipe = recipes.get(request.model)

    if recipe is None:
        raise ToolError(
            f"no recipe '{request.model}' on this node. Available: {', '.join(sorted(recipes)) or 'none'}",
            ERROR_INVALID_REQUEST,
        )

    return recipe, recipes


def require_operation(recipe: dict[str, Any], operation: str) -> None:
    """
    Refuse an operation this recipe does not do, by name (phase-50 D1).

    Not reachable through routing — a recipe that only generates is not declared under
    ``image-edit``, so the hub answers 503 before anything gets here — but a solo caller reaches
    this worker directly, and "FLUX cannot inpaint" is a much better answer than a stack trace out
    of ``AutoPipelineForInpainting``.
    """
    available = operations_of(recipe)

    if operation in available:
        return

    raise ToolError(
        f"'{recipe['id']}' does not do '{operation}'. It does: {', '.join(available)}.",
        ERROR_INVALID_REQUEST,
    )


def require_inpaint(recipe: dict[str, Any]) -> None:
    """
    Refuse a MASKED edit on a recipe that can only do image-to-image, before the model loads
    (phase-92 D2).

    ``edit`` covers both, and the router cannot tell them apart — the mask is a part of the body, not
    a capability. ``derived_pipeline`` would refuse it too, but only after the load: on a CPU that is
    the whole 4 GB read and the caller learns the answer a minute later. Measured on the pinned
    ``diffusers==0.36.0``: ``AutoPipelineForInpainting`` has no entry for ``lcm`` and raises
    ``ValueError`` from ``from_pipe``. ``"inpaint": false`` is where that fact lives; absent means
    the recipe can, which is what every recipe declaring ``edit`` before v3.57 meant.
    """
    if recipe.get("inpaint") is not False:
        return

    raise ToolError(
        f"'{recipe['id']}' edits without a mask only: its pipeline ({recipe.get('pipeline')}) has no "
        "inpainting variant. Send the edit without a mask (the whole picture follows the prompt, "
        "as far as X-InferHub-Image-Strength lets it), or use a recipe that inpaints, such as sd15.",
        ERROR_INVALID_REQUEST,
    )


def edit_steps(recipe: dict[str, Any], steps: int, strength: float) -> int:
    """
    How many denoising steps an image-to-image run ACTUALLY executes — what the progress frames
    count up to and what the fleet meters (phase-50 D3, corrected by phase-92 D3).

    The SD-family pipelines enter the schedule at ``int(steps * strength)`` and skip the rest. An
    LCM does not: ``LCMScheduler.set_timesteps`` uses ``strength`` to choose WHERE in the schedule
    the run starts and still runs every one of ``steps``. Measured on the pinned wheel by counting
    callbacks: 4 steps at strength 0.25, 0.5, 0.75 and 1.0 all ran 4 (timesteps 239→59, 499→139,
    739→199, 999→259). Reading it the SD way would bill half the work at 0.5 and send a progress bar
    that ends at 2 of 2 while two more steps run. ``"strengthKeepsSteps": true`` is where that fact
    lives; ``run_batch`` counts the callbacks and logs any recipe this function is wrong about.
    """
    if recipe.get("strengthKeepsSteps") is True:
        return steps

    return max(1, int(steps * strength))


def clamped_steps(recipe: dict[str, Any], payload: dict[str, Any]) -> int:
    defaults = recipe.get("defaults") or {}
    steps = int(payload.get("steps") or defaults.get("steps") or 30)
    max_steps = int(recipe.get("maxSteps") or 150)

    if steps > max_steps:
        # Clamped rather than refused: a step count above what a recipe is useful at is a request
        # for more quality, not a malformed one, and the response reports what was actually run so
        # the caller is billed for that and can see it.
        log(f"clamping steps {steps} -> {max_steps}")
        steps = max_steps

    return steps


def run_batch(
    request: Request,
    recipe: dict[str, Any],
    pipe: Any,
    *,
    prompt: str,
    negative: str | None,
    count: int,
    seed: Any,
    steps: int,
    reported_steps: int,
    guidance: float,
    width: int,
    height: int,
    geometry: bool = True,
    extra: dict[str, Any] | None = None,
    repair: str | None = None,
    repair_steps: int = 0,
    reproject: str | None = None,
) -> tuple[list[Any], list[dict[str, Any]], list[str], float]:
    """
    The per-image loop, shared by ``generate``, ``edit`` and ``variation``.

    ``reported_steps`` is what the result frame carries and therefore what the fleet meters, and it
    is not always ``steps``: an image-to-image run starts partway down the schedule, so
    ``strength: 0.6`` at 30 steps denoises for 18 of them (phase-50 D3), and a ``diffuse`` seam
    repair adds its own pass on top (phase-55 D5). ``repair_steps`` is how many of ``reported_steps``
    belong to that second pass, which is also what lets the FIRST progress frame carry a total that
    is already right (phase-55 D6).

    ``geometry`` is False for an edit, because the img2img pipelines take their size from the input
    image and **do not accept ``width``/``height`` at all** — the caller's size is honoured by
    resizing the input before it gets here, which is also the only way the mask can be guaranteed to
    still line up with it.
    """
    import torch

    files: list[Any] = []
    images: list[dict[str, Any]] = []
    warnings: list[str] = []
    projection = projection_of(recipe)
    threshold = seam_warn_threshold()
    started = time.monotonic()

    for index in range(count):
        # Every image in a batch gets its own seed, derived from the caller's when they gave one, so
        # `n=4` returns four different pictures AND each one is individually reproducible. A single
        # generator across the batch would make image 3 unreproducible without also rendering 1 and 2.
        image_seed = int(seed) + index if seed is not None else int(torch.seed() % (2**31))
        generator = torch.Generator(device="cpu").manual_seed(image_seed)

        # Per-step progress and cooperative cancellation (phase 47), on the real worker rather than
        # only on the echo one. Both cost a callback: `progress` is a frame the node relays, and
        # `raise_if_cancelled` is what lets a cancel keep the weights — killing the process to
        # abandon one job makes the next caller pay the load.
        #
        # Deliberately NOT decoding the latents to send a preview: that is a VAE decode per step
        # (10-15% of the run) producing intermediate *content*, which nothing here retains.
        ran = [0]

        def on_step(_pipe, step, _timestep, kwargs, _total=reported_steps, _offset=0):
            ran[0] += 1
            request.progress(_offset + step + 1, total_steps=_total)
            request.raise_if_cancelled()
            return kwargs

        arguments: dict[str, Any] = {
            "prompt": prompt,
            "num_inference_steps": steps,

            # WHICH GUIDANCE (phase 49). Qwen's MMDiT pipelines have two: `guidance_scale` is the
            # distilled embedding a step conditions on, and `true_cfg_scale` is real
            # classifier-free guidance against the negative prompt. Passing the wrong one does not
            # error — it produces a picture that is plausible and not what the recipe was tuned
            # for, which is exactly the failure this phase's seam check exists to catch a cousin
            # of. So the recipe names it, defaulting to what every SD-family pipeline calls it.
            str(recipe.get("guidanceParameter") or "guidance_scale"): guidance,
            "generator": generator,
            "callback_on_step_end": on_step,
        }

        if geometry:
            arguments["width"] = width
            arguments["height"] = height

        arguments.update(extra or {})

        if negative:
            arguments["negative_prompt"] = negative

        try:
            result = pipe(**arguments)
        except TypeError as error:
            # A pipeline class that takes no progress callback. Retry once without it rather than
            # failing the job: the picture is what was asked for and the progress bar is not. A
            # negative prompt it cannot take is refused instead (phase-91 D2), never dropped.
            arguments = without_unsupported(error, arguments)
            log(f"{request.model}: {type(pipe).__name__} does not take a progress callback; retrying without it")
            result = pipe(**arguments)

        # The bill is computed before the run (it has to be: the first progress frame carries it),
        # so check it against what the pipeline actually did. A mismatch means a recipe whose step
        # arithmetic nobody measured — the way the SD reading was wrong for an LCM (phase-92 D3).
        # Logged rather than corrected: the frames that already went out carried the old total.
        if "callback_on_step_end" in arguments and ran[0] != reported_steps - repair_steps:
            log(
                f"{request.model}: STEP COUNT MISMATCH: {type(pipe).__name__} ran {ran[0]} steps and "
                f"{reported_steps - repair_steps} were reported. The recipe's step arithmetic is wrong "
                "for this pipeline (see strengthKeepsSteps in python/recipes/README.md)."
            )

        picture = result.images[0]

        described: dict[str, Any] = {
            "width": width,
            "height": height,
            "steps": reported_steps,
            "seed": image_seed,
            "projection": projection,
        }

        # Measured on every panorama and repaired only for a request that asked (phase-49 D5 as
        # phase 55 amended it). The warning is decided from the FINAL number, because a warning
        # about a seam that was closed would be describing an image nobody has.
        if projection == EQUIRECTANGULAR:
            def repair_run(_picture=picture, _seed_generator=generator):
                if repair == SEAM_REPAIR_BLEND:
                    return seam_blend(_picture)

                return seam_diffuse(
                    request,
                    recipe,
                    pipe,
                    _picture,
                    prompt=prompt,
                    negative=negative,
                    guidance=guidance,
                    generator=_seed_generator,

                    # The same nominal count the base pass ran, from which diffusers takes
                    # `int(steps * strength)` — which is exactly `repair_steps`, computed by the
                    # caller before the first progress frame went out.
                    steps=steps,
                    on_step=lambda p, step, t, kwargs: on_step(
                        p, step, t, kwargs, reported_steps, reported_steps - repair_steps),
                )

            picture, measured = repair_seam(picture, repair, repair_run)
            described.update(measured)

            if (delta := measured.get("seamDelta")) is not None \
                    and threshold > 0 and delta > threshold and "seam" not in warnings:
                warnings.append("seam")

            # Phase 88, and only AFTER the seam: the seam is the panorama's, it is measured and
            # repaired on the panorama, and the cube is cut from whatever that left (D4). `width`
            # and `height` stay the render's, because that is what the steps ran on and what the
            # ledger meters (D3); `projection` is what tells a client the bytes are a strip.
            if reproject == REPROJECT_CUBEMAP:
                cube = equirect_to_cubemap(picture)

                if cube is None:
                    if "reproject" not in warnings:
                        warnings.append("reproject")
                else:
                    picture = cube
                    described["projection"] = CUBEMAP

        output = request.output(f"image-{index}.png", "image/png")
        picture.save(output.path, format="PNG")

        files.append(output)
        images.append(described)

    return files, images, warnings, (time.monotonic() - started) * 1000.0


def answer(
    request: Request,
    recipe: dict[str, Any],
    *,
    images: list[dict[str, Any]],
    warnings: list[str],
    steps: int,
    load_ms: float,
    generate_ms: float,
    evicted: list[str],
    prompt_augmented: bool = False,
    trigger: str | None = None,
    extra: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """The result payload, written once so an edit and a generation describe themselves alike."""
    return {
        "model": request.model,
        "steps": steps,
        "device": _device,
        "projection": batch_projection(recipe, images),
        "promptAugmented": prompt_augmented,
        "trigger": trigger,
        "warnings": warnings,
        "images": images,
        # The timing breakdown is what makes a slow request explicable: a swap shows up as seconds
        # of `loadMs` on a request whose `generateMs` is ordinary, and without it the operator's
        # only evidence is "it was slow that one time".
        "timing": {"loadMs": round(load_ms), "generateMs": round(generate_ms)},
        "resident": resident(),
        "evicted": evicted,
        "quantization": recipe.get("quantization") or "none",
        **(extra or {}),
    }


def generate(request: Request):
    recipe, _ = recipe_for(request)
    require_operation(recipe, GENERATE)

    payload = request.payload or {}
    prompt = payload.get("prompt") or ""

    if not prompt:
        raise ToolError("prompt is required", ERROR_INVALID_REQUEST)

    width, height = resolve_size(recipe, payload)
    prompt, prompt_augmented, trigger = apply_trigger(recipe, prompt)
    defaults = recipe.get("defaults") or {}
    steps = clamped_steps(recipe, payload)

    guidance = payload.get("guidance")
    guidance = float(guidance) if guidance is not None else float(defaults.get("guidance", 5.0))
    negative = resolve_negative(recipe, payload, guidance)

    # Asked for, and permitted, before a single step runs — a refusal after two minutes of GPU is
    # the worst possible place to discover a header the operator never allowed.
    repair = resolve_seam_repair(recipe, payload)
    repair_steps = seam_diffuse_steps(steps) if repair == SEAM_REPAIR_DIFFUSE else 0
    reproject = resolve_reproject(recipe, payload)

    pipe, load_ms, evicted = load(recipe, accepted_licenses())

    files, images, warnings, generate_ms = run_batch(
        request,
        recipe,
        pipe,
        prompt=prompt,
        negative=negative,
        count=int(payload.get("n") or 1),
        seed=payload.get("seed"),
        steps=steps,
        reported_steps=steps + repair_steps,
        guidance=guidance,
        width=width,
        height=height,
        repair=repair,
        repair_steps=repair_steps,
        reproject=reproject,
    )

    # The model, the geometry and the seeds. Not the prompt — the node logs this line's *shape*, and
    # a payload that carried the prompt would put it in the one place rule 7 forbids.
    # The trigger is a recipe constant and may be named; the prompt it was appended to may not.
    log(
        f"{request.model}: {len(images)} image(s) at {width}x{height}, "
        f"{steps + repair_steps} steps on {_device}, "
        f"{projection_of(recipe)}{', trigger appended' if prompt_augmented else ''}"
        f"{', seam repair: ' + repair if repair else ''}"
        f"{', reprojected: ' + reproject if reproject else ''}"
        f"{', warnings: ' + ', '.join(warnings) if warnings else ''} "
        f"(load {load_ms / 1000:.1f}s, generate {generate_ms / 1000:.1f}s)"
    )

    return answer(
        request,
        recipe,
        images=images,
        warnings=warnings,
        steps=steps + repair_steps,
        load_ms=load_ms,
        generate_ms=generate_ms,
        evicted=evicted,
        prompt_augmented=prompt_augmented,
        trigger=trigger,
    ), files


# ---- video (phase 57) --------------------------------------------------------------------------


def generate_video(request: Request):
    """
    One clip, one attachment, the same job model an image uses (57 D10).

    It is deliberately *not* ``run_batch``: that loop is per-image and its every argument — ``n``,
    the per-image seed derivation, the seam measurement, the projection — is about a still. Sharing
    it would mean six ``if video`` branches inside the function that is hardest to read, to save a
    loop that runs once.
    """
    import torch

    recipe, _ = recipe_for(request)

    if not is_video(recipe):
        raise ToolError(
            f"'{recipe['id']}' is not a video model. It produces {media_of(recipe)}s; "
            f"ask for it on the images API instead.",
            ERROR_INVALID_REQUEST,
        )

    require_operation(recipe, GENERATE)

    payload = request.payload or {}
    prompt = payload.get("prompt") or ""

    if not prompt:
        raise ToolError("prompt is required", ERROR_INVALID_REQUEST)

    width, height = resolve_size(recipe, payload)
    frames, fps = resolve_duration(recipe, payload)
    prompt, prompt_augmented, trigger = apply_trigger(recipe, prompt)
    defaults = recipe.get("defaults") or {}
    steps = clamped_steps(recipe, payload)

    guidance = payload.get("guidance")
    guidance = float(guidance) if guidance is not None else float(defaults.get("guidance", 5.0))
    require_guidance(recipe, guidance)
    negative = resolve_negative(recipe, payload, guidance)

    # Phase 188, D2–D3: the picture a clip starts from. Read and cropped BEFORE the model loads, so a
    # file that is not a picture costs the caller nothing but the refusal.
    picture = None

    if payload.get("has_image"):
        require_operation(recipe, ANIMATE)
        picture = input_image(request, "image", 0)

        if picture is None:
            raise ToolError("has_image is set but no 'image' attachment arrived", ERROR_INVALID_REQUEST)

        picture = fit_picture(picture, width, height)

    seed = payload.get("seed")
    seed = int(seed) if seed is not None else int(torch.seed() % (2 ** 31))

    pipe, load_ms, evicted = load(recipe, accepted_licenses())
    started = time.monotonic()
    runner = animate_pipeline(pipe, recipe) if picture is not None else pipe

    def on_step(_pipe, step, _timestep, kwargs):
        request.progress(step + 1, total_steps=steps)
        request.raise_if_cancelled()
        return kwargs

    arguments: dict[str, Any] = {
        "prompt": prompt,
        "height": height,
        "width": width,
        "num_frames": frames,
        "num_inference_steps": steps,
        str(recipe.get("guidanceParameter") or "guidance_scale"): guidance,
        "generator": torch.Generator(device="cpu").manual_seed(seed),
        "callback_on_step_end": on_step,
    }

    if negative:
        arguments["negative_prompt"] = negative

    if picture is not None:
        arguments["image"] = picture

    if has_audio(recipe):
        # Kandinsky sizes the waveform from this, so it is the trained rate and never a default.
        arguments["frame_rate"] = fps

    result = runner(**arguments)
    produced = result.frames[0]
    generate_ms = (time.monotonic() - started) * 1000.0

    waveform = None

    if has_audio(recipe):
        waveform = getattr(result, "audio", None)

        if waveform is None:
            # D4: a recipe that promises sound and a pipeline that made none is a failed job, not a
            # silent success — the caller asked this model because it has sound.
            raise ToolError(
                f"'{recipe['id']}' declares \"audio\" but its pipeline returned no waveform",
                ERROR_INVALID_REQUEST,
            )

        waveform = waveform[0]

    output = request.output("video-0.mp4", "video/mp4")
    export_video(produced, output.path, fps, waveform, audio_rate(runner, recipe))

    # The measured duration, not the label the caller used. `seconds: 5` names an offer of 81 frames
    # and 81 frames at 16 fps is 5.0625 seconds — reporting the label would be describing a clip
    # nobody has (46's "meter what was produced", applied to a field).
    rendered = len(produced)
    seconds = round(rendered / fps, 4) if fps > 0 else None

    # The model, the geometry and the seed. NOT the prompt — a prompt is content (rule 7), and the
    # trigger is a recipe constant and may therefore be named (49 D2).
    log(
        f"{request.model}: {rendered} frames at {width}x{height}, {fps:g} fps ({seconds:g}s), "
        f"{steps} steps on {_device}"
        f"{', from a picture' if picture is not None else ''}"
        f"{', with sound' if waveform is not None else ''}"
        f"{', trigger appended' if prompt_augmented else ''} "
        f"(load {load_ms / 1000:.1f}s, generate {generate_ms / 1000:.1f}s)"
    )

    return {
        "model": request.model,
        "steps": steps,
        "device": _device,
        "promptAugmented": prompt_augmented,
        "trigger": trigger,
        "warnings": [],
        "videos": [
            {
                "width": width,
                "height": height,
                "frames": rendered,
                "fps": fps,
                "seconds": seconds,
                "seed": seed,
                "steps": steps,
                "audio": waveform is not None,
                "fromImage": picture is not None,
            }
        ],
        "timing": {"loadMs": round(load_ms), "generateMs": round(generate_ms)},
        "resident": resident(),
        "evicted": evicted,
        "quantization": recipe.get("quantization") or "none",
    }, [output]


# ---- video to video (phase 189) ----------------------------------------------------------------


GREY = 128  # what VACE reads as "make this"; upstream's own example fills with (128, 128, 128)


def probe_clip(path: str) -> dict[str, Any]:
    """
    The source clip's size, rate and length, read by the ffmpeg 57 D2 pinned (D3). Nothing here decodes a frame:
    ``read_frames`` yields its header first, and the generator is closed before the first picture.
    """
    import imageio_ffmpeg

    reader = imageio_ffmpeg.read_frames(path)

    try:
        meta = next(reader)
    except Exception as error:  # noqa: BLE001
        raise ToolError(
            f"the '{VIDEO_PART}' attachment is not a clip this worker can open ({type(error).__name__})",
            ERROR_INVALID_REQUEST,
        ) from error
    finally:
        reader.close()

    size = meta.get("source_size") or meta.get("size")
    duration = float(meta.get("duration") or 0.0)

    if not size or duration <= 0:
        raise ToolError(f"the '{VIDEO_PART}' attachment has no video stream with a length", ERROR_INVALID_REQUEST)

    return {"width": int(size[0]), "height": int(size[1]), "fps": float(meta.get("fps") or 0.0), "seconds": duration}


VIDEO_PART = "video"


def read_clip(path: str, width: int, height: int, fps: float, limit: int | None = None, start: int = 0) -> list[Any]:
    """
    The source's frames at the recipe's trained rate and the clip's size (D3). ffmpeg picks frames by time
    (``fps``), so a 30 fps phone clip is not slowed down, and crops to the aspect before it scales (188 D3's
    centre crop, in the decoder): the frames that reach memory are already the size the model takes.

    ``start`` (phase 190, D3) skips that many frames of the ``fps`` timeline with ``trim`` AFTER ``fps``, so frame N of
    a segment is frame ``start + N`` of the clip as the plan counted it — never a seek by seconds, which lands on
    whichever frame the container's index is nearest to.
    """
    import subprocess

    import imageio
    import numpy as np
    from PIL import Image

    ffmpeg = imageio.plugins.ffmpeg.get_exe()
    command = [
        ffmpeg, "-hide_banner", "-loglevel", "error", "-i", path, "-an",
        "-vf", f"fps={fps:g},scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height}"
        + (f",trim=start_frame={int(start)},setpts=PTS-STARTPTS" if start else ""),
    ]

    if limit is not None:
        command += ["-frames:v", str(limit)]

    command += ["-f", "rawvideo", "-pix_fmt", "rgb24", "-"]
    completed = subprocess.run(command, capture_output=True, check=False)

    if completed.returncode != 0:
        raise ToolError(
            f"could not read the clip (ffmpeg exit {completed.returncode}: "
            f"{completed.stderr.decode(errors='replace').strip()[:300]})",
            ERROR_INVALID_REQUEST,
        )

    frame_bytes = width * height * 3
    count = len(completed.stdout) // frame_bytes
    raw = np.frombuffer(completed.stdout[: count * frame_bytes], dtype=np.uint8).reshape(count, height, width, 3)
    return [Image.fromarray(frame) for frame in raw]


def fit_mask(mask: Any, width: int, height: int):
    """
    The selection at the clip's size: the same centre crop the frames took, then NEAREST, so a mask stays two
    colours rather than growing a grey edge that half-selects (D4).
    """
    from PIL import Image

    source_width, source_height = mask.size
    target = width / height

    if source_width / source_height > target:
        crop_width = max(1, round(source_height * target))
        left = (source_width - crop_width) // 2
        mask = mask.crop((left, 0, left + crop_width, source_height))
    else:
        crop_height = max(1, round(source_width / target))
        top = (source_height - crop_height) // 2
        mask = mask.crop((0, top, source_width, top + crop_height))

    return mask.resize((width, height), Image.NEAREST).point(lambda value: 255 if value >= 128 else 0)


def clip_size(recipe: dict[str, Any], payload: dict[str, Any], source: dict[str, Any]) -> tuple[int, int]:
    """The caller's size, or the recipe's first size in the source's orientation, checked against the list."""
    if payload.get("width") is None or payload.get("height") is None:
        landscape = source["width"] >= source["height"]

        for entry in recipe.get("sizes") or []:
            w, h = (int(part) for part in str(entry).lower().split("x"))

            if (w >= h) == landscape:
                return resolve_size(recipe, payload, fallback=(w, h))

    return resolve_size(recipe, payload)


def edit_duration(recipe: dict[str, Any], payload: dict[str, Any], available: int) -> int:
    """
    How many frames a restyle or an inpaint renders (D3): the duration asked for, or the longest offer the
    source covers. A source longer than every offer is refused when no ``seconds`` was named — cutting it
    silently would hand back a clip shorter than the one sent, which reads as a model that lost the ending.
    """
    pairs = durations_of(recipe)
    fps = fps_of(recipe)
    asked = payload.get("seconds")
    offered = ", ".join(f"{pair['seconds']:g}" for pair in pairs)

    if asked is not None:
        for pair in pairs:
            if abs(pair["seconds"] - float(asked)) < 1e-9:
                if pair["frames"] > available:
                    raise ToolError(
                        f"the clip is {available / fps:.2f} s at {fps:g} fps, shorter than the {float(asked):g} s "
                        f"asked for.",
                        ERROR_INVALID_REQUEST,
                    )

                return pair["frames"]

        raise ToolError(
            f"'{recipe['id']}' cannot edit {float(asked):g} seconds. It offers: {offered}.",
            ERROR_INVALID_REQUEST,
        )

    fitting = [pair for pair in pairs if pair["frames"] <= available]

    if not fitting:
        raise ToolError(
            f"the clip is {available / fps:.2f} s, shorter than the shortest edit '{recipe['id']}' makes "
            f"({pairs[0]['seconds']:g} s).",
            ERROR_INVALID_REQUEST,
        )

    longest = max(pair["frames"] for pair in pairs)

    if available > longest + fps / 2:
        raise ToolError(
            f"the clip is {available / fps:.2f} s and '{recipe['id']}' edits at most "
            f"{max(pair['seconds'] for pair in pairs):g} s in one piece. Name \"seconds\" to edit the start of it "
            f"({offered}), or cut it first.",
            ERROR_INVALID_REQUEST,
        )

    return max(fitting, key=lambda pair: pair["frames"])["frames"]


def extension_window(recipe: dict[str, Any], payload: dict[str, Any]) -> dict[str, Any]:
    """The extension window for the ``seconds`` asked for, or a refusal naming the list (D5)."""
    windows = extensions_of(recipe)
    asked = payload.get("seconds")

    for window in windows:
        if asked is not None and abs(window["seconds"] - float(asked)) < 1e-9:
            return window

    offered = ", ".join(f"{window['seconds']:g}" for window in windows) or "none"
    raise ToolError(
        f"'{recipe['id']}' cannot extend a clip by {asked} seconds. It extends by: {offered}.",
        ERROR_INVALID_REQUEST,
    )


def keep_sound(ffmpeg: str, picture: str, source: str, path: str, shortest: bool) -> None:
    """
    The source's own sound under the new picture (D3: no new sound). ``1:a:0?`` so a silent source is a silent
    clip, not an error; an extension's sound ends where the source did.
    """
    import subprocess

    command = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", picture, "-i", source,
               "-map", "0:v:0", "-map", "1:a:0?", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k"]

    if shortest:
        command.append("-shortest")

    completed = subprocess.run(command + ["-movflags", "+faststart", path], capture_output=True, text=True, check=False)

    if completed.returncode != 0:
        raise ToolError(
            f"could not keep the clip's sound (ffmpeg exit {completed.returncode}: "
            f"{(completed.stderr or '').strip()[:300]})",
            ERROR_INVALID_REQUEST,
        )


def edit_video(request: Request):
    """
    A clip in, a clip out (phase 189): restyled, edited under a mask, or extended, on a VACE pipeline.

    Everything a caller can get wrong is read and refused BEFORE the model loads (188 D2's order): the clip is
    probed and decoded, the mask read and fitted, the window chosen. The conditioning VACE takes is a clip and a
    mask per frame — white is "make this", black is "keep this", and a pixel to be made is grey in the clip.
    """
    import torch
    from PIL import Image

    recipe, _ = recipe_for(request)

    if not is_video(recipe):
        raise ToolError(f"'{recipe['id']}' is not a video model.", ERROR_INVALID_REQUEST)

    payload = request.payload or {}
    operation = str(payload.get("operation") or "").lower()

    # Phase 190: the hub's two steps around a segmented clip. Neither is a caller's word: the routes say restyle, inpaint
    # or extend, and the hub sends these only with Images:Video:Segments on.
    if operation == PLAN:
        return plan_clip(request, recipe, payload)

    if operation == JOIN:
        return join_clip(request, recipe, payload)

    if operation not in VIDEO_EDIT_OPERATIONS:
        raise ToolError(
            f"unknown video-edit operation '{operation}'; this tool does {', '.join(VIDEO_EDIT_OPERATIONS)}",
            ERROR_INVALID_REQUEST,
        )

    require_operation(recipe, operation)
    prompt = payload.get("prompt") or ""

    if not prompt:
        raise ToolError("prompt is required", ERROR_INVALID_REQUEST)

    source_path = next((file.path for file in request.files if file.name == VIDEO_PART), None)

    if source_path is None:
        raise ToolError(f"no '{VIDEO_PART}' attachment arrived", ERROR_INVALID_REQUEST)

    source = probe_clip(source_path)
    width, height = clip_size(recipe, payload, source)
    fps = fps_of(recipe)
    defaults = recipe.get("defaults") or {}
    steps = clamped_steps(recipe, payload)
    guidance = payload.get("guidance")
    guidance = float(guidance) if guidance is not None else float(defaults.get("guidance", 5.0))
    require_guidance(recipe, guidance)
    negative = resolve_negative(recipe, payload, guidance)

    if operation == EXTEND:
        if source["seconds"] > VIDEO_SOURCE_MAX_SECONDS:
            raise ToolError(
                f"the clip is {source['seconds']:.1f} s; an extension takes a clip of at most "
                f"{VIDEO_SOURCE_MAX_SECONDS:g} s, because the whole clip comes back re-encoded with the new part.",
                ERROR_INVALID_REQUEST,
            )

        window = extension_window(recipe, payload)
        frames = read_clip(source_path, width, height, fps)

        if len(frames) < window["context"]:
            raise ToolError(
                f"the clip is {len(frames) / fps:.2f} s; an extension continues from its last "
                f"{window['context'] / fps:.2f} s, so it needs at least that much.",
                ERROR_INVALID_REQUEST,
            )

        total = window["context"] + window["frames"]
        grey = Image.new("RGB", (width, height), (GREY, GREY, GREY))
        conditioning = frames[-window["context"]:] + [grey] * window["frames"]
        masks = [Image.new("L", (width, height), 0)] * window["context"] + [Image.new("L", (width, height), 255)] * window["frames"]
    elif payload.get("start_frame") is not None:
        # Phase 190, D3: one segment of a long clip — the window the plan named, the rest of the clip unread.
        frames = segment_frames(source_path, width, height, fps, payload)
        total = edit_duration(recipe, payload, len(frames))
        frames = frames[:total]
        conditioning = frames
        masks = None
    else:
        # Read one frame past the longest offer, so "longer than every offer" is visible without decoding a
        # whole film into memory.
        longest = max(pair["frames"] for pair in durations_of(recipe))
        frames = read_clip(source_path, width, height, fps, limit=longest + int(fps))
        total = edit_duration(recipe, payload, len(frames))
        frames = frames[:total]
        conditioning = frames
        masks = None

    if operation == INPAINT:
        selected = fit_mask(read_mask(request, payload, source), width, height)
        grey = Image.new("RGB", (width, height), (GREY, GREY, GREY))
        conditioning = [Image.composite(grey, frame, selected) for frame in frames]
        masks = [selected] * total

    seed = payload.get("seed")
    seed = int(seed) if seed is not None else int(torch.seed() % (2 ** 31))

    pipe, load_ms, evicted = load(recipe, accepted_licenses())
    started = time.monotonic()

    def on_step(_pipe, step, _timestep, kwargs):
        request.progress(step + 1, total_steps=steps)
        request.raise_if_cancelled()
        return kwargs

    arguments: dict[str, Any] = {
        "prompt": prompt,
        "video": conditioning,
        "height": height,
        "width": width,
        "num_frames": total,
        "num_inference_steps": steps,
        "guidance_scale": guidance,
        "generator": torch.Generator(device="cpu").manual_seed(seed),
        "callback_on_step_end": on_step,
    }

    if masks is not None:
        arguments["mask"] = masks

    if negative:
        arguments["negative_prompt"] = negative

    if operation == RESTYLE and recipe.get("restyleConditioning") is not None:
        # D2, found by rendering it: at full strength VACE reads the source frames as a control it must match and
        # hands back the clip with its colours pushed — motion and style both kept. Weaker, the prompt reaches the
        # palette and the texture while the motion still follows. An inpaint keeps full strength: the pixels
        # outside the selection are meant to come back as they were.
        arguments["conditioning_scale"] = float(recipe["restyleConditioning"])

    produced = list(pipe(**arguments).frames[0])
    generate_ms = (time.monotonic() - started) * 1000.0

    if operation == EXTEND:
        # D5: the stitched clip — the whole source at the recipe's rate and size, then the new frames.
        # The pipeline answers float frames in [0, 1]; the source's are pictures, so they are put in that form
        # first — export_to_video reads the first frame to decide how to convert every one of them.
        import numpy as np

        out_frames = [np.asarray(frame, dtype=np.float32) / 255.0 for frame in frames] + produced[window["context"]:]
        denoised = total
    else:
        out_frames = produced
        denoised = None

    import imageio

    output = request.output("video-0.mp4", "video/mp4")
    picture_path = output.path + ".picture.mp4"

    try:
        if payload.get("start_frame") is not None:
            # D3: a segment is picture only. The sound is laid once, over the joined clip, never cut with the picture.
            export_video(out_frames, output.path, fps)
        else:
            export_video(out_frames, picture_path, fps)
            keep_sound(imageio.plugins.ffmpeg.get_exe(), picture_path, source_path, output.path, shortest=operation != EXTEND)
    finally:
        try:
            os.remove(picture_path)
        except OSError:
            pass

    rendered = len(out_frames)
    seconds = round(rendered / fps, 4)

    # The model, the operation, the geometry and the seed. Never the prompt, the clip or the mask (rule 7).
    log(
        f"{request.model}: {operation}, {rendered} frames at {width}x{height}, {fps:g} fps ({seconds:g}s), "
        f"{steps} steps over {total} frames on {_device} (load {load_ms / 1000:.1f}s, generate {generate_ms / 1000:.1f}s)"
    )

    video = {
        "width": width,
        "height": height,
        "frames": rendered,
        "fps": fps,
        "seconds": seconds,
        "seed": seed,
        "steps": steps,
        "operation": operation,
    }

    if denoised is not None:
        video["denoisedFrames"] = denoised

    return {
        "model": request.model,
        "steps": steps,
        "device": _device,
        "warnings": [],
        "videos": [video],
        "timing": {"loadMs": round(load_ms), "generateMs": round(generate_ms)},
        "resident": resident(),
        "evicted": evicted,
        "quantization": recipe.get("quantization") or "none",
    }, [output]


# The longest source an extension takes: the whole clip comes back re-encoded, so this bounds the memory a
# request can make this worker hold. 190 cuts longer clips into segments.
VIDEO_SOURCE_MAX_SECONDS = 60.0


def read_mask(request: Request, payload: dict[str, Any], source: dict[str, Any]):
    """An inpaint's selection, refused before the load when it is missing, another size, or without alpha (189 D4)."""
    picture = input_image(request, "mask", 1)

    if picture is None:
        raise ToolError("an inpaint needs a 'mask' attachment", ERROR_INVALID_REQUEST)

    if picture.size != (source["width"], source["height"]):
        # 50 D2: a mask names which pixels, so it is never rescaled to fit a different picture.
        raise ToolError(
            f"the mask is {picture.size[0]}x{picture.size[1]} and the clip is "
            f"{source['width']}x{source['height']}; a mask must be the clip's size.",
            ERROR_INVALID_REQUEST,
        )

    return to_inpaint_mask(picture, str(payload.get("mask_convention") or MASK_CONVENTION_OPENAI))


# ---- one long clip, many machines (phase 190) --------------------------------------------------


PLAN = "plan"
JOIN = "join"

# Frames two neighbouring segments share, crossfaded at the join (D4), when a recipe does not say. Half a second at 16 fps:
# enough for the fade to hide a change of palette, and a tenth of a 5-second segment spent twice.
SEGMENT_OVERLAP_DEFAULT = 8

# A segment's window may come back up to this many frames short of the plan — the plan counts frames from the container's
# duration, the decoder from the stream — and is padded with its last frame. More is the plan's mistake and is refused.
SEGMENT_SHORTFALL = 2


def plan_segments(recipe: dict[str, Any], available: int, max_segments: int) -> dict[str, Any]:
    """
    How a clip of ``available`` frames is cut (D2): the longest offer each, ``start += frames - overlap``, and the last one
    moved back to end on the clip's last frame — more overlap, never a short piece. A clip the longest offer covers (with
    189's half second of slack) is ``whole``: the caller's request runs unchanged.
    """
    fps = fps_of(recipe)
    longest = max(durations_of(recipe), key=lambda pair: pair["frames"])
    length = longest["frames"]
    overlap = int(recipe.get("segmentOverlap", SEGMENT_OVERLAP_DEFAULT))

    if available <= length + fps / 2:
        return {"whole": True, "overlap": 0, "segments": []}

    if not 0 <= overlap < length:
        raise ToolError(f"'{recipe['id']}' declares segmentOverlap {overlap}; it must be 0–{length - 1}.", ERROR_INVALID_REQUEST)

    starts, start = [], 0

    while start + length < available:
        starts.append(start)
        start += length - overlap

    starts.append(available - length)

    if len(starts) > max_segments:
        raise ToolError(
            f"the clip is {available / fps:.1f} s: {len(starts)} segments of {longest['seconds']:g} s, and this hub cuts a clip "
            f"into at most {max_segments} (Images:Video:Segments:MaxSegments).",
            ERROR_INVALID_REQUEST,
        )

    return {
        "whole": False,
        "overlap": overlap,
        "segments": [{"start_frame": s, "frames": length, "seconds": longest["seconds"]} for s in starts],
    }


def plan_clip(request: Request, recipe: dict[str, Any], payload: dict[str, Any]):
    """
    The hub's first question about a long clip (D2): how it is cut. Probed, never decoded, and no model loaded — and
    everything a segment would refuse is refused here instead, before a segment is sent anywhere.
    """
    edit_operation = str(payload.get("edit_operation") or "").lower()

    if edit_operation not in (RESTYLE, INPAINT):
        raise ToolError(f"a plan is for a restyle or an inpaint, not '{edit_operation}'", ERROR_INVALID_REQUEST)

    require_operation(recipe, edit_operation)

    if not payload.get("prompt"):
        raise ToolError("prompt is required", ERROR_INVALID_REQUEST)

    source_path = next((file.path for file in request.files if file.name == VIDEO_PART), None)

    if source_path is None:
        raise ToolError(f"no '{VIDEO_PART}' attachment arrived", ERROR_INVALID_REQUEST)

    source = probe_clip(source_path)
    width, height = clip_size(recipe, payload, source)
    defaults = recipe.get("defaults") or {}
    guidance = payload.get("guidance")
    require_guidance(recipe, float(guidance) if guidance is not None else float(defaults.get("guidance", 5.0)))
    clamped_steps(recipe, payload)

    if edit_operation == INPAINT:
        read_mask(request, payload, source)

    fps = fps_of(recipe)
    # Rounded, not floored: 9.0625 s of a 16 fps clip is 145 frames and 9.06 s (the container's two decimals) must not lose
    # the last one. One frame too many is within a segment's shortfall (SEGMENT_SHORTFALL).
    available = int(round(source["seconds"] * fps))
    plan = plan_segments(recipe, available, int(payload.get("max_segments") or 24))
    plan.update({"fps": fps, "width": width, "height": height, "frames": available})

    log(
        f"{request.model}: plan, {available} frames at {fps:g} fps -> "
        + ("whole" if plan["whole"] else f"{len(plan['segments'])} segments, overlap {plan['overlap']}")
    )

    return {"model": request.model, "warnings": [], "plan": plan}, []


def segment_frames(path: str, width: int, height: int, fps: float, payload: dict[str, Any]) -> list[Any]:
    """A segment's window of the clip (D3), padded by at most ``SEGMENT_SHORTFALL`` frames, or refused."""
    start = int(payload["start_frame"])
    wanted = int(payload.get("segment_frames") or 0)

    if start < 0 or wanted <= 0:
        raise ToolError("a segment needs start_frame >= 0 and segment_frames > 0", ERROR_INVALID_REQUEST)

    frames = read_clip(path, width, height, fps, limit=wanted, start=start)

    if len(frames) < wanted - SEGMENT_SHORTFALL or not frames:
        raise ToolError(
            f"the segment from frame {start} needs {wanted} frames and the clip has {len(frames)} after it",
            ERROR_INVALID_REQUEST,
        )

    return frames + [frames[-1]] * (wanted - len(frames))


def blend_weights(spans: list[tuple[int, int]], covering: list[int], t: int) -> list[float]:
    """
    How much of frame ``t`` each covering segment gives (D4): its distance to its own nearest edge, normalised. Where two
    segments overlap this is the linear crossfade, ``(t - later_start + 1) / (overlap + 1)`` for the later one, so no
    shared frame is either segment alone; where a short clip's last segment reaches back over two (the plan moved it to
    end on the clip's last frame), all three are weighed and the picture still changes smoothly.
    """
    raw = [float(min(t - spans[i][0] + 1, spans[i][1] - t)) for i in covering]
    total = sum(raw)
    return [w / total for w in raw]


def crossfade(frames: list[Any], weights: list[float]):
    """One frame inside an overlap: the covering segments' frames, weighed by ``blend_weights``."""
    import numpy as np

    blended = sum(w * np.asarray(f, dtype=np.float32) for f, w in zip(frames, weights))
    return np.clip(np.rint(blended), 0, 255).astype(np.uint8)


def match_colour(previous: list[Any], current: list[Any], overlap: tuple[int, int]) -> tuple[Any, Any]:
    """
    A per-channel gain and bias that make ``current``'s overlap frames have ``previous``'s mean and spread (D4): measured
    on the GPU rig, two restyled segments of one clip under one seed and prompt came back in two palettes, warm amber and
    cold blue, and a crossfade alone turned that into a half-second dissolve between two looks. ``overlap`` is the pair of
    index ranges, ``(start in previous, start in current)``, and both lists run to the overlap's end. The gain is kept
    within 0.5–2 so a nearly flat overlap (a fade to black) cannot blow a segment up.
    """
    import numpy as np

    first_previous, first_current = overlap
    count = min(len(previous) - first_previous, len(current) - first_current)

    if count <= 0:
        return np.ones(3, dtype=np.float32), np.zeros(3, dtype=np.float32)

    a = np.stack([np.asarray(previous[first_previous + i], dtype=np.float32) for i in range(count)]).reshape(-1, 3)
    b = np.stack([np.asarray(current[first_current + i], dtype=np.float32) for i in range(count)]).reshape(-1, 3)
    spread_a, spread_b = a.std(axis=0), b.std(axis=0)
    gain = np.where(spread_b > 1.0, np.clip(spread_a / np.maximum(spread_b, 1e-6), 0.5, 2.0), 1.0).astype(np.float32)
    bias = (a.mean(axis=0) - gain * b.mean(axis=0)).astype(np.float32)
    return gain, bias


def join_clip(request: Request, recipe: dict[str, Any], payload: dict[str, Any]):
    """
    The segments laid on one timeline (D4): a frame one segment covers is that segment's, a frame two cover is their
    crossfade, and the source's sound is laid over the result. Two segments are held at a time and frames go to the
    encoder as they are made, so a two-minute clip never sits in memory whole.
    """
    import imageio
    import numpy as np

    width, height = int(payload.get("width") or 0), int(payload.get("height") or 0)
    fps = float(payload.get("fps") or 0)
    total = int(payload.get("frames") or 0)
    windows = payload.get("segments") or []

    if width <= 0 or height <= 0 or fps <= 0 or total <= 0 or not windows:
        raise ToolError("a join needs width, height, fps, frames and segments", ERROR_INVALID_REQUEST)

    parts = {file.name: file.path for file in request.files}
    missing = [f"segment-{i}" for i in range(len(windows)) if f"segment-{i}" not in parts]

    if missing or VIDEO_PART not in parts:
        raise ToolError(f"the join is missing {', '.join(missing or [VIDEO_PART])}", ERROR_INVALID_REQUEST)

    spans = [(int(w["start_frame"]), int(w["start_frame"]) + int(w["frames"])) for w in windows]
    loaded: dict[int, list[Any]] = {}

    def frame_of(index: int, t: int):
        if index not in loaded:
            frames = [np.asarray(frame, dtype=np.uint8) for frame in read_clip(parts[f"segment-{index}"], width, height, fps)]

            if not frames:
                raise ToolError(f"segment-{index} holds no frames", ERROR_INVALID_REQUEST)

            # The segment before is still held (the walk frees a segment only once the timeline has left it), already
            # matched to the one before it, so every segment ends up in the first one's colours.
            if index > 0 and index - 1 in loaded and spans[index][0] < spans[index - 1][1]:
                gain, bias = match_colour(loaded[index - 1], frames, (spans[index][0] - spans[index - 1][0], 0))
                frames = [np.clip(np.rint(frame * gain + bias), 0, 255).astype(np.uint8) for frame in frames]

            loaded[index] = frames

        frames = loaded[index]
        return frames[min(t - spans[index][0], len(frames) - 1)]

    output = request.output("video-0.mp4", "video/mp4")
    picture_path = output.path + ".picture.mp4"
    started = time.monotonic()

    try:
        with imageio.get_writer(picture_path, fps=int(round(fps)), quality=5.0, macro_block_size=16) as writer:
            for t in range(total):
                covering = [i for i, (a, b) in enumerate(spans) if a <= t < b] or [len(spans) - 1]

                for done in [i for i in loaded if i < covering[0]]:
                    del loaded[done]

                if len(covering) == 1:
                    frame = np.asarray(frame_of(covering[0], t), dtype=np.uint8)
                else:
                    frame = crossfade([frame_of(i, t) for i in covering], blend_weights(spans, covering, t))

                writer.append_data(frame)
                request.raise_if_cancelled()

        keep_sound(imageio.plugins.ffmpeg.get_exe(), picture_path, parts[VIDEO_PART], output.path, shortest=True)
    finally:
        try:
            os.remove(picture_path)
        except OSError:
            pass

    seconds = round(total / fps, 4)
    join_ms = (time.monotonic() - started) * 1000.0
    log(f"{request.model}: join, {len(spans)} segments into {total} frames at {width}x{height} ({seconds:g}s) in {join_ms / 1000:.1f}s")

    return {
        "model": request.model,
        "warnings": [],
        "videos": [{"width": width, "height": height, "frames": total, "fps": fps, "seconds": seconds, "segments": len(spans)}],
        "timing": {"joinMs": round(join_ms)},
    }, [output]


# ---- lip sync (phase 191) ----------------------------------------------------------------------

# What a lip sync holds in memory at once: the source frames it loops. Bounded in bytes rather than frames, because a
# 1080p frame is six times a 480p one.
LIPSYNC_SOURCE_BYTES_DEFAULT = 3 * 1024 ** 3


def lipsync_parts(request: Request) -> tuple[str, str]:
    paths = {file.name: file.path for file in request.files}

    if lipsync.VIDEO_PART not in paths:
        raise ToolError(f"no '{lipsync.VIDEO_PART}' attachment arrived", ERROR_INVALID_REQUEST)

    if lipsync.AUDIO_PART not in paths:
        raise ToolError(f"no '{lipsync.AUDIO_PART}' attachment arrived", ERROR_INVALID_REQUEST)

    return paths[lipsync.VIDEO_PART], paths[lipsync.AUDIO_PART]


def lipsync_timeline(recipe: dict[str, Any], source_path: str, voice_path: str) -> tuple[dict[str, Any], Any, int, int]:
    """
    Probe the clip and read the voice; refuse, before any model loads, what the job could not finish (191 D3). Answers
    the clip's facts, the voice, the frames on the timeline, and how many source frames may be held.
    """
    try:
        source = lipsync.probe(source_path)
    except Exception as error:  # noqa: BLE001 - anything ffmpeg cannot open is the caller's file
        raise ToolError(f"the clip could not be read as a video: {error}", ERROR_INVALID_REQUEST) from error

    try:
        voice = lipsync.read_voice(voice_path)
    except ValueError as error:
        raise ToolError(str(error), ERROR_INVALID_REQUEST) from error

    seconds = len(voice) / lipsync.WHISPER_RATE
    longest = float(recipe.get("maxVoiceSeconds") or 120)

    if seconds > longest:
        raise ToolError(
            f"the voice is {seconds:.1f} s and '{recipe['id']}' takes at most {longest:g} s of it in one request",
            ERROR_INVALID_REQUEST,
        )

    pixels = source["width"] * source["height"]
    largest = int(recipe.get("maxSourcePixels") or 1920 * 1080)

    if pixels > largest:
        raise ToolError(
            f"the clip is {source['width']}x{source['height']}; '{recipe['id']}' takes at most {largest} pixels a frame "
            "(1920x1080). Scale it down first: the face is worked at 256x256 whatever the frame size.",
            ERROR_INVALID_REQUEST,
        )

    frames = lipsync.timeline_frames(seconds, source["fps"])

    if frames < 1:
        raise ToolError("the voice is shorter than one frame of the clip", ERROR_INVALID_REQUEST)

    budget = int(recipe.get("maxSourceBytes") or LIPSYNC_SOURCE_BYTES_DEFAULT)
    held = max(1, budget // (pixels * 3))
    return source, voice, frames, held


def lip_sync(request: Request):
    """
    A clip and a voice in; the clip, as long as the voice, with the mouth following it (191 D1-D3). With segments on, a
    hub asks for a plan, then for windows of the timeline, then for the join (D6) — all three arrive here.
    """
    payload = request.payload or {}
    recipe, _ = recipe_for(request)

    if not lipsync.is_lipsync(recipe):
        raise ToolError(f"'{recipe['id']}' is not a lip-sync model", ERROR_INVALID_REQUEST)

    # D4, the worker's lock: the node states the key into the environment, and a solo caller naming the recipe meets it.
    if not flag("INFERHUB_IMAGE_LIPSYNC"):
        raise ToolError(
            "lip sync is off on this node (Tools:Image:LipSync:Enabled is false)", ERROR_MODEL_UNAVAILABLE
        )

    if payload.get("consent") is not True:
        raise ToolError(
            "consent must be true: it states that every person whose face is in the clip agreed", ERROR_INVALID_REQUEST
        )

    operation = str(payload.get("operation") or "").lower()

    if operation == JOIN:
        return lipsync_join(request, recipe, payload)

    source_path, voice_path = lipsync_parts(request)
    source, voice, frames, held = lipsync_timeline(recipe, source_path, voice_path)

    if operation == PLAN:
        return lipsync_plan(request, recipe, payload, source, frames)

    start = int(payload.get("start_frame") or 0)
    count = int(payload.get("segment_frames") or (frames - start))

    if start < 0 or count < 1 or start + count > frames:
        raise ToolError(
            f"the window {start}+{count} is outside the {frames} frames the voice makes", ERROR_INVALID_REQUEST
        )

    # Every segment of one clip reads the same source frames, so each loops the clip at the same length (D6).
    wanted = min(frames, held + 1)
    model, load_ms, evicted = load(recipe, accepted_licenses())
    started = time.monotonic()
    picture = lipsync.read_frames(source_path, wanted)

    if len(picture) > held:
        raise ToolError(
            f"the voice needs more than {held} frames of the clip and the clip has more than that: at "
            f"{source['width']}x{source['height']} this node holds {held} source frames ({held / source['fps']:.1f} s). "
            "Send a shorter clip; it is looped forwards and backwards for as long as the voice runs.",
            ERROR_INVALID_REQUEST,
        )

    if not picture:
        raise ToolError("the clip has no frames ffmpeg can read", ERROR_INVALID_REQUEST)

    prompts = model.voice_windows(voice, source["fps"])
    rendered, faced = lipsync.render(
        model,
        picture,
        prompts,
        start,
        count,
        lambda done, total: request.progress(done, total_steps=total),
        request.raise_if_cancelled,
    )

    if faced == 0:
        raise ToolError(
            "no face was found in the clip: lip sync needs a face turned towards the camera", ERROR_INVALID_REQUEST
        )

    output = request.output("video-0.mp4", "video/mp4")
    picture_path = output.path + ".picture.mp4"
    segment = payload.get("segment_frames") is not None

    try:
        lipsync.encode(rendered, source["fps"], picture_path)

        if segment:
            # D6: a segment is picture only, marked all the same; the voice is laid once, over the joined clip.
            lipsync.mark_only(picture_path, output.path, recipe["id"])
        else:
            lipsync.mux(picture_path, voice_path, output.path, recipe["id"], count / source["fps"])
    finally:
        try:
            os.remove(picture_path)
        except OSError:
            pass

    generate_ms = (time.monotonic() - started) * 1000.0
    seconds = round(count / source["fps"], 4)

    # Counts and geometry. Never the clip, the voice or what was said (rule 7).
    log(
        f"{request.model}: lipsync, {count} frames ({faced} with a face) at {source['width']}x{source['height']}, "
        f"{source['fps']:g} fps ({seconds:g}s) from {len(picture)} source frames on {_device} "
        f"(load {load_ms / 1000:.1f}s, generate {generate_ms / 1000:.1f}s)"
    )

    return {
        "model": request.model,
        "steps": 1,
        "device": _device,
        "warnings": [] if faced == count else [f"{count - faced} of {count} frames had no face and are the clip's own"],
        "videos": [
            {
                "width": source["width"],
                "height": source["height"],
                "frames": count,
                "fps": source["fps"],
                "seconds": seconds,
                "steps": 1,
                "operation": lipsync.KIND_LIPSYNC,
                # One UNet pass per frame with a face: that is what the card did (57 D4's unit).
                "denoisedFrames": max(1, faced),
                "aiGenerated": True,
            }
        ],
        "timing": {"loadMs": round(load_ms), "generateMs": round(generate_ms)},
        "resident": resident(),
        "evicted": evicted,
        "quantization": "none",
    }, [output]


def lipsync_plan(request: Request, recipe: dict[str, Any], payload: dict[str, Any], source: dict[str, Any], frames: int):
    """
    D6: every output frame depends on its own source frame and its own slice of the voice, so the cut needs no overlap
    and the join no blend. Segments of ``segmentFrames``; a voice that fits one is ``whole``.
    """
    size = max(1, int(recipe.get("segmentFrames") or 250))
    limit = int(payload.get("max_segments") or 24)
    starts = list(range(0, frames, size))

    if len(starts) > limit:
        raise ToolError(
            f"the voice makes {frames} frames, {len(starts)} segments of {size}; this hub allows {limit} "
            "(Images:Video:Segments:MaxSegments)",
            ERROR_INVALID_REQUEST,
        )

    whole = len(starts) == 1
    plan = {
        "fps": source["fps"],
        "width": source["width"],
        "height": source["height"],
        "frames": frames,
        "overlap": 0,
        "whole": whole,
        "segments": [] if whole else [
            {"start_frame": s, "frames": min(size, frames - s), "seconds": round(min(size, frames - s) / source["fps"], 4)}
            for s in starts
        ],
    }

    log(f"{request.model}: lipsync plan, {frames} frames at {source['fps']:g} fps -> " + ("whole" if whole else f"{len(starts)} segments"))
    return {"model": request.model, "warnings": [], "plan": plan}, []


def lipsync_join(request: Request, recipe: dict[str, Any], payload: dict[str, Any]):
    """The segments end to end, with no re-encode, and the voice laid once under them (D6)."""
    started = time.monotonic()
    parts = {file.name: file.path for file in request.files}
    spans = payload.get("segments") or []

    if lipsync.AUDIO_PART not in parts:
        raise ToolError(f"the join needs the '{lipsync.AUDIO_PART}' part for the voice", ERROR_INVALID_REQUEST)

    missing = [i for i in range(len(spans)) if f"segment-{i}" not in parts]

    if not spans or missing:
        raise ToolError(f"the join is missing segment(s) {missing or 'all'}", ERROR_INVALID_REQUEST)

    fps = float(payload.get("fps") or 25)
    total = int(payload.get("frames") or sum(int(span.get("frames") or 0) for span in spans))
    output = request.output("video-0.mp4", "video/mp4")
    picture_path = output.path + ".picture.mp4"

    try:
        lipsync.concat([parts[f"segment-{i}"] for i in range(len(spans))], picture_path)
        lipsync.mux(picture_path, parts[lipsync.AUDIO_PART], output.path, recipe["id"], total / fps)
    finally:
        try:
            os.remove(picture_path)
        except OSError:
            pass

    seconds = round(total / fps, 4)
    join_ms = (time.monotonic() - started) * 1000.0
    width, height = int(payload.get("width") or 0), int(payload.get("height") or 0)
    log(f"{request.model}: lipsync join, {len(spans)} segments into {total} frames ({seconds:g}s) in {join_ms / 1000:.1f}s")

    return {
        "model": request.model,
        "warnings": [],
        "videos": [{"width": width, "height": height, "frames": total, "fps": fps, "seconds": seconds,
                    "segments": len(spans), "aiGenerated": True}],
        "timing": {"joinMs": round(join_ms)},
    }, [output]


# ---- editing (phase 50) ------------------------------------------------------------------------


MASK_CONVENTION_OPENAI = "openai"
MASK_CONVENTION_LUMINANCE = "luminance"


def input_image(request: Request, role: str, index: int):
    """
    One of the request's attachments, by the role the edge gave it.

    The edge names the parts ``image`` and ``mask`` rather than passing the filename the caller
    chose: a filename is metadata about somebody's day (phase-42 D5) and it has no business
    crossing the mesh, and a role is what this worker actually needs to know.
    """
    from PIL import Image

    for candidate in request.files:
        if candidate.name == role:
            path = candidate.path
            break
    else:
        if index >= len(request.files):
            return None

        path = request.files[index].path

    try:
        with Image.open(path) as opened:
            return opened.copy()
    except Exception as error:  # noqa: BLE001
        raise ToolError(
            f"the '{role}' attachment is not an image this worker can open ({type(error).__name__})",
            ERROR_INVALID_REQUEST,
        ) from error


def to_inpaint_mask(mask, convention: str):
    """
    Turn the caller's mask into the one ``diffusers`` wants: WHITE is the area to inpaint.

    THE TWO CONVENTIONS ARE OPPOSITE (phase-50 D2). OpenAI's edits API treats a fully TRANSPARENT
    pixel as the area to edit, so the diffusers mask is the *inverse of the alpha channel*.
    ``luminance`` is for a caller who already has a white-is-edit mask and says so — an unknown
    value never reaches here, because the edge refuses it.

    A MASK WITH NO ALPHA IS REFUSED, not guessed at. Under the OpenAI convention a fully opaque
    image means "edit nothing", which no caller has ever intended; reading it as "edit everything"
    would be a silent substitution of the most destructive possible interpretation, and reading it
    as "edit nothing" would return the input image with a 200 on it.
    """
    from PIL import Image, ImageChops

    if convention == MASK_CONVENTION_LUMINANCE:
        return mask.convert("L")

    if mask.mode not in ("RGBA", "LA", "PA") and "transparency" not in mask.info:
        raise ToolError(
            "this mask has no alpha channel, and OpenAI's convention says the TRANSPARENT pixels "
            "are the area to edit — so there is nothing here to edit. Export the mask with an "
            "alpha channel (transparent where the edit goes), or send "
            "X-InferHub-Mask-Convention: luminance if your mask is white where the edit goes.",
            ERROR_INVALID_REQUEST,
        )

    alpha = mask.convert("RGBA").getchannel("A")

    # Inverted: transparent (alpha 0) becomes white (255), which is what the pipeline inpaints.
    return ImageChops.invert(Image.merge("L", (alpha,)))


def edit(request: Request, operation: str):
    """
    ``/v1/images/edits`` and ``/v1/images/variations``, on the same pipeline family (phase 50).

    A mask makes it inpainting and no mask makes it plain image-to-image; a variation is
    image-to-image with no prompt at all, which is why it is a separate op rather than an edit with
    an empty string — "more of this picture" and "change this picture" are different requests and
    only one of them has words in it.
    """
    from PIL import Image

    recipe, _ = recipe_for(request)
    require_operation(recipe, operation)

    payload = request.payload or {}
    source = input_image(request, "image", 0)

    if source is None:
        raise ToolError("this request carried no image to edit", ERROR_INVALID_REQUEST)

    source = source.convert("RGB")
    width, height = resolve_size(recipe, payload, fallback=source.size)

    if source.size != (width, height):
        source = source.resize((width, height), Image.LANCZOS)

    mask = None

    if payload.get("has_mask"):
        require_inpaint(recipe)
        raw_mask = input_image(request, "mask", 1)

        if raw_mask is None:
            raise ToolError("this request declared a mask and carried none", ERROR_INVALID_REQUEST)

        if raw_mask.size != (width, height):
            # NOT resized. A mask is a statement about *which pixels*, and scaling one is scaling
            # somebody's selection — the edit would land next to what they chose, which looks like
            # a bad model rather than a bad mask.
            raise ToolError(
                f"the mask is {raw_mask.size[0]}x{raw_mask.size[1]} and the image is {width}x{height}. "
                "A mask names pixels, so it is never rescaled: export it at the image's own size.",
                ERROR_INVALID_REQUEST,
            )

        mask = to_inpaint_mask(raw_mask, str(payload.get("mask_convention") or MASK_CONVENTION_OPENAI))

    defaults = recipe.get("defaults") or {}
    strength = payload.get("strength")

    if strength is None:
        strength = defaults.get("strength")

    if strength is None:
        raise ToolError(
            f"'{recipe['id']}' has no default strength and none was given. Send "
            "X-InferHub-Image-Strength between 0 and 1 (0.75 is a good first try: high enough to "
            "follow the prompt, low enough to keep the picture).",
            ERROR_INVALID_REQUEST,
        )

    strength = float(strength)
    steps = clamped_steps(recipe, payload)

    # What actually runs: both what the progress frames count up to and what the fleet meters
    # (phase-50 D3). Not always `int(steps * strength)` — an LCM runs every step (phase-92 D3).
    effective = edit_steps(recipe, steps, strength)

    repair = resolve_seam_repair(recipe, payload)
    repair_steps = seam_diffuse_steps(steps) if repair == SEAM_REPAIR_DIFFUSE else 0
    reproject = resolve_reproject(recipe, payload)

    guidance = payload.get("guidance")
    guidance = float(guidance) if guidance is not None else float(defaults.get("guidance", 5.0))
    negative = resolve_negative(recipe, payload, guidance)

    prompt = "" if operation == VARIATION else (payload.get("prompt") or "")

    if operation == EDIT and not prompt:
        raise ToolError("prompt is required for an edit", ERROR_INVALID_REQUEST)

    prompt, prompt_augmented, trigger = apply_trigger(recipe, prompt) if prompt else (prompt, False, None)

    pipe, load_ms, evicted = load(recipe, accepted_licenses())
    working = derived_pipeline(pipe, recipe, inpaint=mask is not None)

    extra: dict[str, Any] = {"image": source, "strength": strength}

    if mask is not None:
        extra["mask_image"] = mask

    files, images, warnings, generate_ms = run_batch(
        request,
        recipe,
        working,
        prompt=prompt,
        negative=negative,
        count=int(payload.get("n") or 1),
        seed=payload.get("seed"),
        steps=steps,
        reported_steps=effective + repair_steps,
        guidance=guidance,
        width=width,
        height=height,
        geometry=False,
        extra=extra,
        repair=repair,
        repair_steps=repair_steps,
        reproject=reproject,
    )

    # The operation, the geometry, the strength and the steps that ran. Never the prompt, and never
    # anything about the picture that came in — an uploaded image is content in exactly the sense
    # an uploaded recording is (phase-42 D5).
    log(
        f"{request.model}: {operation}, {len(images)} image(s) at {width}x{height}, "
        f"strength {strength:.2f} ({effective} of {steps} steps){', masked' if mask is not None else ''}"
        f"{', seam repair: ' + repair if repair else ''}"
        f"{', reprojected: ' + reproject if reproject else ''} "
        f"on {_device} (load {load_ms / 1000:.1f}s, generate {generate_ms / 1000:.1f}s)"
    )

    return answer(
        request,
        recipe,
        images=images,
        warnings=warnings,
        steps=effective + repair_steps,
        load_ms=load_ms,
        generate_ms=generate_ms,
        evicted=evicted,
        prompt_augmented=prompt_augmented,
        trigger=trigger,
        extra={"operation": operation, "strength": strength, "masked": mask is not None},
    ), files


def derived_pipeline(pipe: Any, recipe: dict[str, Any], inpaint: bool):
    """
    An inpainting or image-to-image pipeline over the SAME loaded components (phase-50 D1).

    ``from_pipe`` reuses the UNet, the VAE and the text encoders rather than loading a second copy,
    so an edit costs no extra VRAM and no extra seconds — which is the whole reason the edit
    capability does not need a second entry in the residency budget. A recipe that declares ``edit``
    against a pipeline family diffusers cannot re-derive fails HERE, naming the class, rather than
    somewhere inside a forward pass.
    """
    from diffusers import AutoPipelineForImage2Image, AutoPipelineForInpainting

    factory = AutoPipelineForInpainting if inpaint else AutoPipelineForImage2Image

    try:
        derived = factory.from_pipe(pipe)
    except Exception as error:  # noqa: BLE001
        raise ToolError(
            f"'{recipe['id']}' declares this operation, but diffusers cannot derive "
            f"{'an inpainting' if inpaint else 'an image-to-image'} pipeline from "
            f"{type(pipe).__name__} ({type(error).__name__}: {error}). Remove the operation from "
            "the recipe, or point it at a pipeline family that supports it.",
            ERROR_INVALID_REQUEST,
        ) from error

    derived.set_progress_bar_config(disable=True)
    return derived


def pull(request: Request):
    """
    Fetch a recipe's weights and prove them loadable, reporting progress as chunks (phase-48 D4).

    THE PERCENTAGE IS DELIBERATELY ABSENT. `huggingface_hub` gives no download callback, and a
    denominator this worker would have to guess is a number a dashboard would happily plot —
    phase-28 D5's line. What it reports instead is a fact: how many mebibytes have landed in the
    cache since the pull started.
    """
    recipe, _ = recipe_for(request)
    accepted = accepted_licenses()

    if not is_licensed(recipe, accepted):
        raise ToolError(
            f"'{recipe['id']}' is licensed under '{licence_id(recipe)}', which this node has not "
            f"accepted. Add \"{licence_id(recipe)}\" to Tools:Image:AcceptedLicenses if you have "
            f"read it ({licence_of(recipe).get('url') or 'see the model repository'}).",
            ERROR_MODEL_UNAVAILABLE,
        )

    if not flag("INFERHUB_ALLOW_MODEL_DOWNLOAD"):
        raise ToolError(
            f"this node may not fetch weights: Tools:AllowModelDownload is false. Pre-fetch "
            f"'{recipe['id']}' out of band with:\n  {prefetch_command(recipe)}",
            ERROR_MODEL_UNAVAILABLE,
        )

    if is_ready(recipe):
        request.chunk({"status": "already-present", "model": recipe["id"]})
        # v3.115.1, found on the published image: a recipe written over weights already on disk (the node wrote it
        # again after its file was removed) was ready and never declared — only a fetch re-declared.
        redeclare()
        return {"model": recipe["id"], "status": "already-present", "ready": True}

    request.chunk({"status": "downloading", "model": recipe["id"], "repo": recipe["repo"]})

    baseline = cache_bytes()
    stop = threading.Event()

    def watch() -> None:
        while not stop.wait(5.0):
            landed = max(0, cache_bytes() - baseline) // (1024 ** 2)
            request.chunk({"status": f"downloading ({landed} MiB)", "model": recipe["id"], "mib": landed})

    monitor = threading.Thread(target=watch, daemon=True, name="pull-progress")
    monitor.start()

    try:
        fetch(recipe)
    finally:
        stop.set()

    request.chunk({"status": "verifying", "model": recipe["id"]})
    log(f"'{recipe['id']}' is ready")
    redeclare()

    return {"model": recipe["id"], "status": "ready", "ready": True}


def delete(request: Request):
    """Drop the readiness marker and the cached revision. Never touches another recipe's blobs."""
    recipe, _ = recipe_for(request)

    marker = ready_marker(recipe)

    if os.path.exists(marker):
        os.remove(marker)

    removed = 0

    try:
        from huggingface_hub import scan_cache_dir

        cache = scan_cache_dir()
        revisions = [
            revision.commit_hash
            for repo in cache.repos
            if repo.repo_id == recipe["repo"]
            for revision in repo.revisions
        ]

        if revisions:
            strategy = cache.delete_revisions(*revisions)
            removed = strategy.expected_freed_size
            strategy.execute()
    except Exception as error:  # noqa: BLE001 - a cache we cannot scan is not a failed command
        log(f"could not remove '{recipe['id']}' from the cache: {type(error).__name__}: {error}")

    with _loaded_lock:
        _loaded.pop(recipe["id"], None)
        _base_of.pop(recipe["id"], None)

    free_vram()
    log(f"'{recipe['id']}' removed ({removed // (1024 ** 2)} MiB freed)")
    redeclare()

    return {"model": recipe["id"], "status": "deleted", "freedBytes": removed}


def capability_frames(recipes: dict[str, dict[str, Any]], ready: list[str]) -> list[dict[str, Any]]:
    """
    The three kinds this worker declares, split by what each ready recipe can do (phase-50 D1,
    extended in phase-57 D3).

    ``image`` is the generators, ``image-edit`` is the ones that also edit or vary, and ``video`` is
    the recipes whose ``media`` says so. Separate kinds rather than one kind with an operation list,
    because the router filters on ``(kind, model)`` and nothing else — teaching it to read a nested
    operation set would mean teaching the affinity, the queue and the saturation logic the same
    thing.

    **All three frames are always sent, empty ones included.** An empty list is a declaration that
    this node serves nothing under that kind, which is exactly what a box holding only
    ``flux-schnell`` should say about editing; omitting the frame would leave the node's previous
    declaration standing, and a node that quietly kept offering an edit it can no longer do is a 502
    waiting for somebody.
    """
    pictures = [i for i in ready if media_of(recipes[i]) == MEDIA_IMAGE]
    videos = [i for i in ready if media_of(recipes[i]) == MEDIA_VIDEO]

    editable = [i for i in pictures if {EDIT, VARIATION} & set(operations_of(recipes[i]))]
    generating = [i for i in pictures if GENERATE in operations_of(recipes[i])]

    # An encoder that is not there is checked once per declaration rather than per request: a node
    # that cannot write an mp4 declares no video at all (57 D8), so the hub never routes one here.
    encodes = can_encode_video()
    filming = [i for i in videos if GENERATE in operations_of(recipes[i])] if encodes else []

    # Phase 189, D1: a recipe that takes a clip in is declared under the fourth kind, and only there unless it
    # also generates — a model never run from text must never be routed a text clip.
    cutting = [i for i in videos if set(VIDEO_EDIT_OPERATIONS) & set(operations_of(recipes[i]))] if encodes else []

    # Phase 191: a fifth frame, always sent, for the same reason the others are.
    syncing = [i for i in ready if media_of(recipes[i]) == lipsync.MEDIA_LIPSYNC] if encodes else []

    return [
        {"kind": "image", "models": generating},
        {"kind": "image-edit", "models": editable},
        {"kind": "video", "models": filming},
        {"kind": KIND_VIDEO_EDIT, "models": cutting},
        {"kind": lipsync.KIND_LIPSYNC, "models": syncing},
    ]


def describe_offering(recipes: dict[str, dict[str, Any]], ready: list[str]) -> str:
    frames = capability_frames(recipes, ready)

    return (
        f"offering recipes: {', '.join(frames[0]['models']) or 'none'}"
        f" (editing: {', '.join(frames[1]['models']) or 'none'};"
        f" video: {', '.join(frames[2]['models']) or 'none'};"
        f" video editing: {', '.join(frames[3]['models']) or 'none'};"
        f" lip sync: {', '.join(frames[4]['models']) or 'none'})"
    )


def redeclare() -> None:
    """
    Re-report what is ready, after a pull or a delete moved the answer.

    The node re-applies its own narrowing clamp to this and re-reports the node to its coordinator
    (v3.14.1). Widening is still refused there: every id here is a recipe file the operator put on
    the box, and this can only ever be a subset of what the manifest granted.
    """
    if _worker is None:
        return

    global _offerable

    recipes = load_recipes()

    # Phase 121: a recipe the node wrote after this process started is weighed by the same gates now, rather than
    # waiting for a restart; a refusal was logged when it was weighed first.
    if _weighed:
        _offerable = offered(recipes, _device, quiet=True)

    ready = [i for i in _offerable if i in recipes and is_ready(recipes[i])]
    log(describe_offering(recipes, ready))
    _worker.redeclare(capability_frames(recipes, ready))


def cache_bytes() -> int:
    total = 0

    for root, _dirs, names in os.walk(os.path.join(hf_home(), "hub")):
        for name in names:
            try:
                total += os.path.getsize(os.path.join(root, name))
            except OSError:
                continue

    return total


# ---- startup -----------------------------------------------------------------------------------


def describe_fetch_failure(recipe: dict[str, Any], error: Exception) -> str:
    """
    Say what to do about it, not only what happened (v3.16.2).

    A GATED REPOSITORY is the case worth spelling out, and it was found by running the published
    image: `black-forest-labs/FLUX.1-schnell` is Apache-2.0 — so InferHub's licence gate lets it
    through, correctly — and Hugging Face *still* requires you to accept terms on the model page and
    present a token. The raw error for that is ``GatedRepoError: 401 Client Error`` plus a request
    id, which reads as "the model is gone" rather than "click accept".

    It is deliberately a different sentence from the licence refusal. Accepting a licence tells THIS
    NODE it may run a model; a token is how HUGGING FACE decides whether to hand the weights over,
    and telling somebody to edit `AcceptedLicenses` when the fix is a token wastes their afternoon.
    """
    name = type(error).__name__
    detail = str(error)[:300]

    if "GatedRepo" in name or "401" in detail or "gated" in detail.lower():
        return (
            f"{name}: this repository is GATED on Hugging Face. Accept the terms at "
            f"https://huggingface.co/{recipe['repo']} with the account you are using, then set "
            f"Tools:Image:HuggingFaceToken to a read token. This is separate from "
            f"Tools:Image:AcceptedLicenses, which is this node's own consent and does not carry a "
            f"credential."
        )

    return f"{name}: {detail}"


def fetch_order(recipes: dict[str, dict[str, Any]], missing: list[str]) -> list[str]:
    """
    Cheapest first, and anything already in the cache before anything that is not (v3.16.2).

    ALPHABETICAL ORDER WAS A BUG. `missing` used to be walked in sorted order, so on a box where
    `sd15` and `sdxl` were already downloaded and only needed re-proving, a 40 GB `qwen-image`
    fetch queued ahead of them and the node declared NOTHING for as long as it ran. "The model
    appears when it is ready" stops being true the moment an unrelated large model is in front of
    it — and the one somebody is waiting for is almost never the alphabetically first.

    So: already-downloaded first (seconds to re-prove), then by declared VRAM ascending as the only
    proxy for download size a recipe carries.
    """
    hub = os.path.join(hf_home(), "hub")

    def cached(identifier: str) -> bool:
        repo = recipes[identifier]["repo"].replace("/", "--")
        return os.path.isdir(os.path.join(hub, f"models--{repo}"))

    return sorted(missing, key=lambda i: (not cached(i), int(recipes[i].get("vramMiB") or 0), i))


def prefetch_missing(worker: Worker, recipes: dict[str, dict[str, Any]], offerable: list[str]) -> None:
    """
    Fetch, prove, and RE-DECLARE — on a background thread, never inside a request (v3.14.1).

    Each model that lands re-declares immediately rather than waiting for the batch, because the
    first one is usually the one somebody is waiting for.
    """
    missing = fetch_order(recipes, [i for i in offerable if not is_ready(recipes[i])])

    if not missing:
        return

    if not flag("INFERHUB_ALLOW_MODEL_DOWNLOAD"):
        # The third opt-in (phase-42 D4). Refused, named, and with the command to run — a message
        # that only says "no" leaves the operator guessing.
        for identifier in missing:
            log(
                f"not offering '{identifier}': its weights are not on this box and "
                f"Tools:AllowModelDownload is false. Pre-fetch them with:\n"
                f"  {prefetch_command(recipes[identifier])}"
            )
        return

    for index, identifier in enumerate(missing):
        recipe = recipes[identifier]

        # v3.52: what is still to come, so an on-demand node keeps this process until it is empty.
        # Sent after a failure too, or a model that will never land would pin the worker forever.
        remaining = missing[index + 1:]

        try:
            log(
                f"fetching weights for '{identifier}' from {recipe['repo']}@{recipe['revision'][:12]} "
                f"(variant={recipe.get('variant') or 'default'}, "
                f"quantization={recipe.get('quantization') or 'none'}) into {hf_home()}. "
                "This runs in the background; the recipe is offered when it completes."
            )
            fetch(recipe)
        except Exception as error:  # noqa: BLE001 - one bad model must not stop the others
            log(f"could not fetch '{identifier}': {describe_fetch_failure(recipe, error)}")
            ready = [i for i in offerable if is_ready(recipes[i])]
            worker.redeclare(capability_frames(recipes, ready), fetching=remaining)
            continue

        ready = [i for i in offerable if is_ready(recipes[i])]
        log(f"'{identifier}' is ready; {describe_offering(recipes, ready)}")
        worker.redeclare(capability_frames(recipes, ready), fetching=remaining)


def main() -> None:
    global _device, _offerable, _weighed, _worker

    recipes = load_recipes()

    if not recipes:
        log(f"no recipes found under {recipes_directory()}, so this worker offers nothing")
        Worker(capabilities=capability_frames({}, [])).run(handle)
        return

    _device = select_device()

    if _device != "cuda" and flag("INFERHUB_IMAGE_REQUIRE_GPU", default=True):
        # A tool that loads happily on a CPU and then serves four-minute requests is not a slow
        # feature, it is a node the fleet keeps routing to: the hub sees a healthy capability and
        # every caller pays for the discovery. Refusing costs one log line, read by the person who
        # can fix it. Phase-35 D4 vs phase-37 D4, applied to a number.
        raise SystemExit(
            f"[{TOOL_ID}] no CUDA device is reachable and Tools:Image:RequireGpu is true, so this "
            "worker will not start. Set Tools:Image:RequireGpu=false to run on the CPU "
            "(lcm-dreamshaper at 512x512 is seconds, sd15 tens of seconds; sdxl at 1024x1024 is minutes)."
        )

    _offerable = offered(recipes, _device)
    _weighed = True
    offerable = _offerable
    ready = [identifier for identifier in offerable if is_ready(recipes[identifier])]

    log(
        f"catalogue: {len(recipes)} recipe(s), {len(offerable)} offerable on this box, "
        f"at most {resident_limit()} resident at a time"
    )
    log(
        describe_offering(recipes, ready)
        + (f" (fetching: {', '.join(i for i in offerable if i not in ready)})" if len(ready) < len(offerable) else "")
    )

    worker = Worker(
        capabilities=capability_frames(recipes, ready),
        on_idle=lambda: unload_all("idle"),
        vram_total_mib=_vram_total_mib,
        # Exactly what prefetch_missing will attempt, and nothing when it may not download at all.
        fetching=(
            fetch_order(recipes, [i for i in offerable if i not in ready])
            if flag("INFERHUB_ALLOW_MODEL_DOWNLOAD")
            else []
        ),
    )
    _worker = worker

    # Daemon: a fetch in flight must not keep the process alive past a SIGTERM. An interrupted
    # download resumes from its `.incomplete` blob on the next start, so nothing is lost.
    threading.Thread(
        target=prefetch_missing, args=(worker, recipes, offerable), daemon=True, name="prefetch"
    ).start()

    worker.run(handle)


if __name__ == "__main__":
    main()
