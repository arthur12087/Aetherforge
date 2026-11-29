extends SceneTree
# Retargets Quaternius Universal Animation Library clips (CC0, UE-style 65-joint
# rig) onto the three ally rigs and rewrites only the AnimationLibrary of each
# character wrapper. Run through scripts/Retarget-UAL.ps1.
#
# Method: every mapped target bone copies the source bone's world-space rotation
# delta after its rest direction is aligned to the source rest direction
# (T = S * S0^-1 * A^-1 * T0, A = arc(source rest dir -> target rest dir)).
# The A-pose ally rigs therefore follow the T-pose source without arms passing
# through the body. Hips height follows the pelvis scaled by leg length, the
# lowest skinned body vertex is planted on the rest floor every frame, loops are
# made seamless and in place, and coat/cloak bones hang and clear the thighs.

const FPS := 30.0
# Expedition march speed (Expedition.Speed / TrialMotion expedition leg).
const MARCH_SPEED_MPS := 2.4
const RIG_MAP := {
	"Hips": "pelvis", "Spine": "spine_01", "Chest": "spine_03", "Neck": "neck_01", "Head": "Head",
	"Shoulder_L": "clavicle_l", "UpperArm_L": "upperarm_l", "LowerArm_L": "lowerarm_l", "Hand_L": "hand_l",
	"Shoulder_R": "clavicle_r", "UpperArm_R": "upperarm_r", "LowerArm_R": "lowerarm_r", "Hand_R": "hand_r",
	"UpperLeg_L": "thigh_l", "LowerLeg_L": "calf_l", "Foot_L": "foot_l", "Toe_L": "ball_l",
	"UpperLeg_R": "thigh_r", "LowerLeg_R": "calf_r", "Foot_R": "foot_r", "Toe_R": "ball_r",
}
const CHILD := {
	"Hips": "Spine", "Spine": "Chest", "Chest": "Neck", "Neck": "Head",
	"Shoulder_L": "UpperArm_L", "UpperArm_L": "LowerArm_L", "LowerArm_L": "Hand_L",
	"Shoulder_R": "UpperArm_R", "UpperArm_R": "LowerArm_R", "LowerArm_R": "Hand_R",
	"UpperLeg_L": "LowerLeg_L", "LowerLeg_L": "Foot_L", "Foot_L": "Toe_L",
	"UpperLeg_R": "LowerLeg_R", "LowerLeg_R": "Foot_R", "Foot_R": "Toe_R",
}
# Clip spec keys: src (UAL1/UAL2), clips (one or more source clips played back to
# back), loop, speed (playback rate), start/end (seconds on the joined source
# timeline, end < 0 = full), impact ("auto" = fastest hand frame, or source
# seconds), settle (source seconds; default impact + 0.45 s), stride (march).
# Selection favours readability on the 976x180 bar: front-facing swings, short
# hit reactions, no root travel.
# The pack's jog covers 5.0 m per cycle (measured on UAL1_Standard_RM); 0.8x
# playback with 60 % leg swing amplitude gives ~2.5 m/s at ~100 steps/min.
const JOG := {"src": "UAL1", "clips": ["Jog_Fwd_Loop"], "loop": true, "speed": 0.8, "stride": 5.0, "stride_scale": 0.6, "torso_scale": 0.5}
# Hit reactions keep the arms of the idle (weapon/shield stay up) and take
# hips, spine, head and legs from the unarmed source reaction.
# Gunner march: the rifle rides one-handed at the hip, muzzle forward and down,
# while the free arm swings with the jog and the torso keeps half its bob. The
# earlier version froze both arms and the torso in the two-handed pistol aim,
# which read as running while aiming.
const JOG_RIFLE_HIP := {"src": "UAL1", "clips": ["Jog_Fwd_Loop"], "loop": true, "speed": 0.8, "stride": 5.0, "stride_scale": 0.6,
	"torso_scale": 0.5, "arm_scale": {"L": 0.7, "R": 0.2}, "aim_dir": [0.12, -0.42, 1.0], "aim_hold": 0.85}
const HIT := {"src": "UAL1", "clips": ["Hit_Chest"], "arms_from": "idle"}
const HIT_HEAD := {"src": "UAL1", "clips": ["Hit_Head"], "arms_from": "idle"}
const HIT_HEAVY := {"src": "UAL1", "clips": ["Hit_Chest"], "speed": 0.7, "arms_from": "idle"}
# The source fall travels ~0.5 m back and twists; the ally collapses in place,
# straight back along the envelope's long axis, with damped arms.
const DEATH := {"src": "UAL1", "clips": ["Death01"], "in_place": true, "hold_facing": true, "arms_from": "idle", "arms_blend": 0.45, "fps": 60.0}
const CLIPS := {
	"ally-01-guard": {
		"idle": {"src": "UAL2", "clips": ["Idle_Shield_Loop"], "loop": true},
		"march": JOG,
		"attack_melee": {"src": "UAL1", "clips": ["Sword_Attack"], "impact": "auto"},
		# Horizontal sweep: the source spins 120 degrees, so facing is held and
		# only the torso and arms carry the swing.
		"attack_melee_b": {"src": "UAL2", "clips": ["Sword_Regular_A"], "end": 0.33, "impact": "auto", "settle": 0.33, "hold_facing": true},
		"shield_brace": {"src": "UAL2", "clips": ["Shield_OneShot"]},
		"hurt": HIT,
		"hurt_head": HIT_HEAD,
		"hurt_heavy": {"src": "UAL2", "clips": ["Idle_Shield_Break"]},
		"death": DEATH,
	},
	"ally-02-gunner": {
		"idle": {"src": "UAL1", "clips": ["Pistol_Idle_Loop"], "loop": true},
		"march": JOG_RIFLE_HIP,
		"attack_ranged": {"src": "UAL1", "clips": ["Pistol_Shoot"], "impact": "auto"},
		"hurt": HIT,
		"hurt_head": HIT_HEAD,
		"hurt_heavy": HIT_HEAVY,
		"death": DEATH,
	},
	"ally-03-alchemist": {
		"idle": {"src": "UAL1", "clips": ["Idle_Loop"], "loop": true},
		"march": JOG,
		"attack_ranged": {"src": "UAL2", "clips": ["OverhandThrow"], "impact": "auto", "torso_scale": 0.55},
		"cast_heal": {"src": "UAL1", "clips": ["Spell_Simple_Enter", "Spell_Simple_Shoot"], "impact": 0.633},
		"hurt": HIT,
		"hurt_head": HIT_HEAD,
		"hurt_heavy": HIT_HEAVY,
		"death": DEATH,
	},
}
# The pistol clips hold a one-handed pistol; the Gunner's rifle socket expects
# a different hand roll. One hand-local correction makes the barrel point at
# the rig front on the shot frame and is applied to every Gunner clip.
const AIM := {"ally-02-gunner": "attack_ranged"}
# Extra candidates added only with --audition (contact sheets, never shipped).
const AUDITION := {
	"cand_sword_regular_b": {"src": "UAL2", "clips": ["Sword_Regular_B"], "impact": "auto"},
	"cand_melee_hook": {"src": "UAL2", "clips": ["Melee_Hook"], "impact": "auto"},
	"cand_sword_block": {"src": "UAL2", "clips": ["Sword_Block"]},
	"cand_walk": {"src": "UAL1", "clips": ["Walk_Loop"], "loop": true},
	"cand_consume": {"src": "UAL2", "clips": ["Consume"]},
	"cand_spell_idle": {"src": "UAL1", "clips": ["Spell_Simple_Idle_Loop"], "loop": true},
}

var _args := {}
var _sources := {}
var _report := {}


func _initialize() -> void:
	for arg in OS.get_cmdline_user_args():
		var parts := arg.trim_prefix("--").split("=", true, 1)
		_args[parts[0]] = parts[1] if parts.size() > 1 else "true"
	run.call_deferred()


func run() -> void:
	var failed := false
	for key in ["ual1", "ual2"]:
		if not _args.has(key):
			printerr("Missing --%s=<UAL Standard GLB>" % key)
			quit(2)
			return
		_sources[key.to_upper()] = load_source(_args[key])
	var only: String = _args.get("only", "")
	for character: String in CLIPS:
		if only != "" and only != character:
			continue
		var result: Dictionary = await retarget_character(character)
		_report[character] = result
		failed = failed or not result.get("ok", false)
	_report["sources"] = {"UAL1": _sources.UAL1.sha256, "UAL2": _sources.UAL2.sha256}
	if _args.has("report"):
		var file := FileAccess.open(_args["report"], FileAccess.WRITE)
		file.store_string(JSON.stringify(_report, "  "))
		file.close()
	print("UAL RETARGET %s" % ("FAIL" if failed else "DONE"))
	quit(1 if failed else 0)


func load_source(path: String) -> Dictionary:
	var document := GLTFDocument.new()
	var state := GLTFState.new()
	if document.append_from_file(path, state) != OK:
		push_error("Cannot read " + path)
		return {}
	var scene := document.generate_scene(state)
	root.add_child(scene)
	var skeleton := scene.find_children("*", "Skeleton3D", true, false)[0] as Skeleton3D
	var player := scene.find_children("*", "AnimationPlayer", true, false)[0] as AnimationPlayer
	return {"skeleton": skeleton, "player": player, "path": path, "sha256": FileAccess.get_sha256(path)}


# --- Pose helpers (pure FK; independent of the scene tree update order) -----

static func rest_locals(skeleton: Skeleton3D) -> Array[Transform3D]:
	var result: Array[Transform3D] = []
	for bone in skeleton.get_bone_count():
		result.append(skeleton.get_bone_rest(bone))
	return result


static func globals(skeleton: Skeleton3D, locals: Array[Transform3D]) -> Array[Transform3D]:
	var result: Array[Transform3D] = []
	result.resize(locals.size())
	for bone in locals.size():
		var parent := skeleton.get_bone_parent(bone)
		result[bone] = locals[bone] if parent < 0 else result[parent] * locals[bone]
	return result


static func sample_source(skeleton: Skeleton3D, clip: Animation, t: float) -> Array[Transform3D]:
	var locals := rest_locals(skeleton)
	var positions := {}
	var rotations := {}
	for track in clip.get_track_count():
		var bone := skeleton.find_bone(String(clip.track_get_path(track).get_concatenated_subnames()))
		if bone < 0:
			continue
		match clip.track_get_type(track):
			Animation.TYPE_POSITION_3D: positions[bone] = clip.position_track_interpolate(track, t)
			Animation.TYPE_ROTATION_3D: rotations[bone] = clip.rotation_track_interpolate(track, t)
	for bone in locals.size():
		var rest := locals[bone]
		var rotation: Quaternion = rotations.get(bone, rest.basis.get_rotation_quaternion())
		var position: Vector3 = positions.get(bone, rest.origin)
		locals[bone] = Transform3D(Basis(rotation), position)
	return locals


static func direction(rest: Array[Transform3D], bone: int, child: int) -> Vector3:
	if child >= 0:
		return (rest[child].origin - rest[bone].origin).normalized()
	return rest[bone].basis.y.normalized()


# --- Retarget ---------------------------------------------------------------

func retarget_character(character: String) -> Dictionary:
	var path := "res://Assets/Characters/%s/%s.tscn" % [character, character]
	var wrapper := (load(path) as PackedScene).instantiate() as Node3D
	root.add_child(wrapper)
	var rig := {
		"skeleton": wrapper.find_children("*", "Skeleton3D", true, false)[0] as Skeleton3D,
		"track_root": "",
	}
	var skeleton: Skeleton3D = rig.skeleton
	# Track paths are relative to the AnimationPlayer root (the imported Model).
	rig.track_root = str(wrapper.get_node("VisualPivot/Model").get_path_to(skeleton))
	var body := wrapper.find_children("*", "MeshInstance3D", true, false).filter(
		func(node): return (node as MeshInstance3D).skin != null)[0] as MeshInstance3D
	rig.skin = SkinnedPoints.new(body, skeleton)
	rig.rest = rest_locals(skeleton)
	rig.rest_global = globals(skeleton, rig.rest)
	# Planted 1 cm above the rest floor (the DCC clips sat 7-8 mm above it), so
	# interpolation between 30 Hz keys stays above y = 0.
	rig.floor = maxf(0.0, (rig.skin as SkinnedPoints).min_y(rig.rest_global)) + 0.01
	rig.hand_fix = Quaternion.IDENTITY
	rig.poses = {}
	var result := {"floor_rest_y": rig.floor, "clips": {}, "ok": true}
	var specs: Dictionary = CLIPS[character].duplicate()
	if _args.has("audition"):
		specs.merge(AUDITION)
	if AIM.has(character):
		var aim: Dictionary = build_clip(AIM[character], specs[AIM[character]], rig)
		rig.hand_fix = aim_fix(wrapper, skeleton, aim)
		rig.barrel = barrel_in_hand(wrapper)
		result["hand_fix"] = [rig.hand_fix.x, rig.hand_fix.y, rig.hand_fix.z, rig.hand_fix.w]
	var library := {}
	for name: String in specs:
		var clip := build_clip(name, specs[name], rig)
		library[name] = clip.animation
		result.clips[name] = clip.report
	wrapper.queue_free()
	if _args.has("write"):
		write_library(path, character, library)
		result["written"] = true
		result["framing"] = await update_framing(path)
	return result


func barrel_in_hand(wrapper: Node3D) -> Vector3:
	var socket := wrapper.find_children("Socket_Weapon_R", "BoneAttachment3D", true, false)[0] as BoneAttachment3D
	var weapon := socket.get_child(0) as Node3D
	var muzzle := weapon.find_child("Muzzle", true, false) as Node3D
	return (weapon.transform * muzzle.position).normalized()


func aim_fix(wrapper: Node3D, skeleton: Skeleton3D, aim: Dictionary) -> Quaternion:
	# Barrel direction in the hand frame: socket child -> muzzle marker.
	var socket := wrapper.find_children("Socket_Weapon_R", "BoneAttachment3D", true, false)[0] as BoneAttachment3D
	var weapon := socket.get_child(0) as Node3D
	var muzzle := weapon.find_child("Muzzle", true, false) as Node3D
	var barrel := (weapon.transform * muzzle.position).normalized()
	var hand_world: Quaternion = aim.hand_world_at_impact
	return Quaternion(barrel, (hand_world.inverse() * Vector3.BACK).normalized())


func build_clip(name: String, spec: Dictionary, rig: Dictionary) -> Dictionary:
	var target: Skeleton3D = rig.skeleton
	var target_rest: Array[Transform3D] = rig.rest
	var target_rest_global: Array[Transform3D] = rig.rest_global
	var skin: SkinnedPoints = rig.skin
	var source: Dictionary = _sources[spec.src]
	var src_skeleton := source.skeleton as Skeleton3D
	var segments: Array[Animation] = []
	var total := 0.0
	for clip_name: String in spec.clips:
		var segment := (source.player as AnimationPlayer).get_animation(clip_name)
		segments.append(segment)
		total += segment.length
	var loop: bool = spec.get("loop", false)
	var speed: float = spec.get("speed", 1.0)
	var start: float = spec.get("start", 0.0)
	var end: float = spec.get("end", -1.0)
	if end < 0:
		end = total
	var length := (end - start) / speed
	var src_rest := globals(src_skeleton, rest_locals(src_skeleton))
	var pelvis := src_skeleton.find_bone("pelvis")

	# Per-bone constant offset O = S0^-1 * A^-1 * T0 (world rotations).
	var offsets := {}
	for bone_name: String in RIG_MAP:
		var t_bone := target.find_bone(bone_name)
		var s_bone := src_skeleton.find_bone(RIG_MAP[bone_name])
		var t_child := target.find_bone(CHILD.get(bone_name, ""))
		var s_child := src_skeleton.find_bone(RIG_MAP.get(CHILD.get(bone_name, ""), ""))
		var a := Quaternion(direction(src_rest, s_bone, s_child), direction(target_rest_global, t_bone, t_child))
		offsets[t_bone] = [s_bone, src_rest[s_bone].basis.get_rotation_quaternion().inverse() * a.inverse() *
			target_rest_global[t_bone].basis.get_rotation_quaternion()]

	var hips := target.find_bone("Hips")
	var t_leg := target_rest_global[hips].origin.y - target_rest_global[target.find_bone("Foot_L")].origin.y
	var s_leg := src_rest[src_skeleton.find_bone("thigh_l")].origin.y - src_rest[src_skeleton.find_bone("foot_l")].origin.y
	var leg_scale := t_leg / s_leg
	var extras := Extras.new(target, target_rest, target_rest_global)
	var weapon_hand := target.find_bone("Hand_R")
	var hand_fix: Quaternion = rig.hand_fix

	# Fast falls bake at 60 Hz so interpolation never dips through the floor.
	var fps: float = spec.get("fps", FPS)
	var frames := maxi(2, roundi(length * fps) + (0 if loop else 1))
	var poses: Array = []
	for frame in frames:
		var t := start + (end - start) * (frame / float(frames) if loop else frame / float(frames - 1))
		var segment_index := 0
		while segment_index < segments.size() - 1 and t > segments[segment_index].length:
			t -= segments[segment_index].length
			segment_index += 1
		var src_global := globals(src_skeleton, sample_source(src_skeleton, segments[segment_index], t))
		var locals: Array[Transform3D] = target_rest.duplicate()
		var world_rot := {}
		for bone in target.get_bone_count():
			var parent := target.get_bone_parent(bone)
			var parent_rot := Quaternion.IDENTITY if parent < 0 else world_rot[parent] as Quaternion
			var rotation: Quaternion
			if offsets.has(bone):
				var pair: Array = offsets[bone]
				rotation = parent_rot.inverse() * (src_global[pair[0]].basis.get_rotation_quaternion() * pair[1])
				if bone == weapon_hand:
					rotation = rotation * hand_fix
			else:
				rotation = extras.local_rotation(bone, locals, world_rot, parent_rot)
			rotation = rotation.normalized()
			locals[bone] = Transform3D(Basis(rotation), target_rest[bone].origin)
			world_rot[bone] = parent_rot * rotation
		var offset := (src_global[pelvis].origin - src_rest[pelvis].origin) * leg_scale
		locals[hips].origin = target_rest_global[hips].origin + offset
		poses.append(locals)

	if spec.get("hold_facing", false):
		# Yaw from the hips' lateral axis on the floor plane: stays defined
		# for a body lying on its back, unlike Euler angles.
		var lateral := func(t: Transform3D) -> float:
			var x := t.basis.x
			return atan2(-x.z, x.x)
		var first_yaw: float = lateral.call(poses[0][hips])
		for frame in frames:
			var t: Transform3D = poses[frame][hips]
			var yaw: float = wrapf(lateral.call(t) - first_yaw, -PI, PI)
			poses[frame][hips] = Transform3D(Basis(Vector3.UP, -yaw) * t.basis, t.origin)
	if spec.has("torso_scale"):
		var k: float = spec.torso_scale
		for bone_name in ["Spine", "Chest"]:
			var bone := target.find_bone(bone_name)
			# Loops damp toward their cycle mean, one-shots toward the first frame.
			var reference: Quaternion = (poses[0][bone] as Transform3D).basis.get_rotation_quaternion()
			if loop:
				var sum := Vector4.ZERO
				for frame in frames:
					var q: Quaternion = (poses[frame][bone] as Transform3D).basis.get_rotation_quaternion()
					if q.dot(reference) < 0:
						q = -q
					sum += Vector4(q.x, q.y, q.z, q.w)
				sum = sum.normalized()
				reference = Quaternion(sum.x, sum.y, sum.z, sum.w)
			for frame in frames:
				var t: Transform3D = poses[frame][bone]
				poses[frame][bone] = Transform3D(Basis(reference.slerp(t.basis.get_rotation_quaternion(), k)), t.origin)
	if spec.has("arms_from"):
		# Layered upper body: arms (and with upper_from_idle the spine and head)
		# keep the referenced clip's first pose; blend < 1 only damps them.
		var base: Array = rig.poses[spec.arms_from]
		var blend: float = spec.get("arms_blend", 1.0)
		var upper: bool = spec.get("upper_from_idle", false)
		for bone in target.get_bone_count():
			var bone_name := target.get_bone_name(bone)
			var arm := bone_name.begins_with("Shoulder_") or bone_name.contains("Arm_") or bone_name.begins_with("Hand_")
			var torso := upper and bone_name in ["Spine", "Chest", "Neck", "Head"]
			if not (arm or torso):
				continue
			var held: Transform3D = (base[0] as Array)[bone]
			for frame in frames:
				var t: Transform3D = poses[frame][bone]
				poses[frame][bone] = Transform3D(Basis(t.basis.get_rotation_quaternion().slerp(
					held.basis.get_rotation_quaternion(), blend)), t.origin)
		# Panels that depend on arms/legs do not, so nothing else is recomputed.
	if spec.has("arm_scale"):
		# Per-side arm swing: bones move toward their cycle mean (1 = source swing).
		var scales: Dictionary = spec.arm_scale
		for bone in target.get_bone_count():
			var bone_name := target.get_bone_name(bone)
			var side := bone_name.right(1)
			var arm := bone_name.begins_with("Shoulder_") or bone_name.contains("Arm_") or bone_name.begins_with("Hand_")
			if not arm or not scales.has(side):
				continue
			var k: float = scales[side]
			var reference: Quaternion = (poses[0][bone] as Transform3D).basis.get_rotation_quaternion()
			var sum := Vector4.ZERO
			for frame in frames:
				var q: Quaternion = (poses[frame][bone] as Transform3D).basis.get_rotation_quaternion()
				if q.dot(reference) < 0:
					q = -q
				sum += Vector4(q.x, q.y, q.z, q.w)
			sum = sum.normalized()
			var mean := Quaternion(sum.x, sum.y, sum.z, sum.w)
			for frame in frames:
				var t: Transform3D = poses[frame][bone]
				poses[frame][bone] = Transform3D(Basis(mean.slerp(t.basis.get_rotation_quaternion(), k)), t.origin)
	if spec.has("aim_dir") and rig.has("barrel"):
		# The barrel is steered toward aim_dir (skeleton space, +Z = rig front)
		# on every frame, so torso twist and bob do not wave the rifle around;
		# aim_hold < 1 keeps that share of the steering and leaves some sway.
		var aim_dir: Vector3 = Vector3(spec.aim_dir[0], spec.aim_dir[1], spec.aim_dir[2]).normalized()
		var hold: float = spec.get("aim_hold", 1.0)
		var barrel: Vector3 = rig.barrel
		for frame in frames:
			var h: Quaternion = globals(target, poses[frame])[weapon_hand].basis.get_rotation_quaternion()
			var current: Vector3 = (h * barrel).normalized()
			var wanted: Vector3 = current.slerp(aim_dir, hold).normalized()
			var extra := Quaternion(barrel, (h.inverse() * wanted).normalized())
			var t: Transform3D = poses[frame][weapon_hand]
			poses[frame][weapon_hand] = Transform3D(Basis(t.basis.get_rotation_quaternion() * extra), t.origin)

	# Shorter strides: leg bones move toward their cycle mean.
	if spec.has("stride_scale"):
		var k: float = spec.stride_scale
		for bone in target.get_bone_count():
			var bone_name := target.get_bone_name(bone)
			if not (bone_name.contains("Leg") or bone_name.begins_with("Foot") or bone_name.begins_with("Toe")):
				continue
			var reference: Quaternion = (poses[0][bone] as Transform3D).basis.get_rotation_quaternion()
			var sum := Vector4.ZERO
			for frame in frames:
				var q: Quaternion = (poses[frame][bone] as Transform3D).basis.get_rotation_quaternion()
				if q.dot(reference) < 0:
					q = -q
				sum += Vector4(q.x, q.y, q.z, q.w)
			sum = sum.normalized()
			var mean := Quaternion(sum.x, sum.y, sum.z, sum.w)
			for frame in frames:
				var q: Quaternion = (poses[frame][bone] as Transform3D).basis.get_rotation_quaternion()
				poses[frame][bone] = Transform3D(Basis(mean.slerp(q, k)), (poses[frame][bone] as Transform3D).origin)
		var hips_y := 0.0
		for frame in frames:
			hips_y += poses[frame][hips].origin.y
		hips_y /= frames
		for frame in frames:
			poses[frame][hips].origin.y = hips_y + (poses[frame][hips].origin.y - hips_y) * k

	# Every clip stays over the wrapper origin on XZ (the wrapper marches in
	# place and the domain owns positions); loops keep their sway below.
	if spec.get("in_place", not loop):
		for frame in frames:
			var o: Vector3 = poses[frame][hips].origin
			poses[frame][hips].origin = Vector3(target_rest_global[hips].origin.x, o.y, target_rest_global[hips].origin.z)

	# In place: loops lose their linear XZ drift and are centred on the rest hips.
	if loop:
		var first: Vector3 = poses[0][hips].origin
		var last: Vector3 = poses[frames - 1][hips].origin
		var mean := Vector3.ZERO
		for frame in frames:
			var drift := (last - first) * (frame / float(frames))
			poses[frame][hips].origin -= Vector3(drift.x, 0, drift.z)
			mean += poses[frame][hips].origin
		mean /= frames
		for frame in frames:
			poses[frame][hips].origin -= Vector3(mean.x - target_rest_global[hips].origin.x, 0,
				mean.z - target_rest_global[hips].origin.z)

	# Plant: the lowest skinned body vertex returns to the rest floor each frame.
	var lift_range := [INF, -INF]
	var panel_tilt := 0.0
	var hand_speed := []
	var hand_world := []
	var previous_hands := []
	for frame in frames:
		var locals: Array[Transform3D] = []
		locals.assign(poses[frame])
		# Body (without cloth) on the floor; cloth trapped under a fallen body
		# may lift it by up to 25 cm before the panels themselves are tilted.
		var body_global := globals(target, locals)
		var lift: float = rig.floor - skin.min_y(body_global, -1)
		var cloth_lift: float = rig.floor - skin.min_y(body_global)
		lift = maxf(lift, minf(cloth_lift, lift + 0.25))
		poses[frame][hips].origin.y += lift
		locals[hips].origin.y += lift
		lift_range = [minf(lift_range[0], lift), maxf(lift_range[1], lift)]
		var pose_global := globals(target, locals)
		# Cloth panels never enter the floor: tilt each one up just enough.
		for panel: int in skin.panels.values():
			if skin.min_y(pose_global, panel) >= rig.floor:
				continue
			var parent_world := pose_global[target.get_bone_parent(panel)].basis.get_rotation_quaternion()
			var original := locals[panel].basis.get_rotation_quaternion()
			var world := parent_world * original
			var axis := (world * Vector3.DOWN).cross(Vector3.UP)
			axis = axis.normalized() if axis.length() > 0.001 else Vector3.RIGHT
			# Pick the tilt direction that raises the panel, then bisect the angle.
			var sign := 1.0
			locals[panel] = Transform3D(Basis(parent_world.inverse() * Quaternion(axis, 0.2) * world), locals[panel].origin)
			var plus := skin.min_y(globals(target, locals), panel)
			locals[panel] = Transform3D(Basis(parent_world.inverse() * Quaternion(axis, -0.2) * world), locals[panel].origin)
			if skin.min_y(globals(target, locals), panel) > plus:
				sign = -1.0
			var low := 0.0
			var high := PI * 0.75
			for i in 12:
				var angle := (low + high) * 0.5
				locals[panel] = Transform3D(Basis(parent_world.inverse() * Quaternion(axis, sign * angle) * world), locals[panel].origin)
				if skin.min_y(globals(target, locals), panel) < rig.floor:
					low = angle
				else:
					high = angle
			locals[panel] = Transform3D(Basis(parent_world.inverse() * Quaternion(axis, sign * high) * world), locals[panel].origin)
			poses[frame][panel] = locals[panel]
			panel_tilt = maxf(panel_tilt, high)
			pose_global = globals(target, locals)
		var hands := [pose_global[target.find_bone("Hand_L")].origin, pose_global[weapon_hand].origin]
		var fastest := 0.0
		if not previous_hands.is_empty():
			for i in 2:
				fastest = maxf(fastest, ((hands[i] as Vector3) - (previous_hands[i] as Vector3)).length() * fps)
		hand_speed.append(fastest)
		hand_world.append(pose_global[weapon_hand].basis.get_rotation_quaternion())
		previous_hands = hands

	var animation := Animation.new()
	animation.resource_name = name
	animation.length = frames / fps if loop else (frames - 1) / fps
	animation.loop_mode = Animation.LOOP_LINEAR if loop else Animation.LOOP_NONE
	animation.step = 1.0 / fps
	var position_track := animation.add_track(Animation.TYPE_POSITION_3D)
	animation.track_set_path(position_track, NodePath(rig.track_root + ":Hips"))
	for frame in frames:
		animation.position_track_insert_key(position_track, frame / fps, poses[frame][hips].origin)
	for bone in target.get_bone_count():
		var track := animation.add_track(Animation.TYPE_ROTATION_3D)
		animation.track_set_path(track, NodePath(rig.track_root + ":" + target.get_bone_name(bone)))
		var previous := Quaternion.IDENTITY
		for frame in frames:
			var q: Quaternion = (poses[frame][bone] as Transform3D).basis.get_rotation_quaternion()
			if frame > 0 and previous.dot(q) < 0:
				q = -q
			previous = q
			animation.rotation_track_insert_key(track, frame / fps, q)
	var report := {"source": "+".join(spec.clips), "source_file": spec.src, "loop": loop, "speed": speed,
		"length_s": animation.length, "frames": frames, "leg_scale": leg_scale, "plant_lift_m": lift_range,
		"max_panel_floor_tilt_deg": rad_to_deg(panel_tilt)}
	if spec.has("stride"):
		# Source stride per cycle (root-motion pack), scaled by leg length.
		var stride: float = spec.stride * leg_scale * spec.get("stride_scale", 1.0)
		animation.set_meta("stride_m", stride)
		report["stride_m"] = stride
		report["visual_speed_mps"] = stride / animation.length
		report["march_speed_mps"] = MARCH_SPEED_MPS
	var impact_frame := -1
	if spec.has("impact"):
		if spec.impact is String:
			impact_frame = 0
			for frame in frames:
				if hand_speed[frame] > hand_speed[impact_frame]:
					impact_frame = frame
		else:
			impact_frame = roundi((float(spec.impact) - start) / speed * fps)
		var impact := impact_frame / fps
		var settle: float = minf(animation.length, impact + 0.45) if not spec.has("settle") \
			else minf(animation.length, (float(spec.settle) - start) / speed)
		animation.add_marker("impact", impact)
		animation.add_marker("settle", settle)
		report["impact_s"] = impact
		report["settle_s"] = settle
		report["hand_peak_mps"] = hand_speed[impact_frame]
	rig.poses[name] = poses
	return {"animation": animation, "report": report,
		"hand_world_at_impact": hand_world[maxi(impact_frame, 0)]}


# Measures every clip at 60 Hz (skinned body + rigid props, wrapper space) and
# grows metadata/framing_aabb by 2 cm wherever a pose leaves it; it never shrinks.
func update_framing(path: String) -> Dictionary:
	var scene := ResourceLoader.load(path, "", ResourceLoader.CACHE_MODE_IGNORE_DEEP) as PackedScene
	var wrapper := scene.instantiate() as Node3D
	root.add_child(wrapper)
	await process_frame
	var skeleton := wrapper.find_children("*", "Skeleton3D", true, false)[0] as Skeleton3D
	var player := wrapper.find_children("*", "AnimationPlayer", true, false)[0] as AnimationPlayer
	var attachments := wrapper.find_children("*", "BoneAttachment3D", true, false)
	var meshes := []
	for node in wrapper.find_children("*", "MeshInstance3D", true, false):
		var mesh := node as MeshInstance3D
		if mesh.name == "ContactShadow" or mesh.mesh == null:
			continue
		for surface in mesh.mesh.get_surface_count():
			var arrays := mesh.mesh.surface_get_arrays(surface)
			meshes.append({"node": mesh, "vertices": arrays[Mesh.ARRAY_VERTEX], "bones": arrays[Mesh.ARRAY_BONES],
				"weights": arrays[Mesh.ARRAY_WEIGHTS]})
	var lo := Vector3.INF
	var hi := -Vector3.INF
	for clip: String in player.get_animation_list():
		var animation := player.get_animation(clip)
		player.stop()
		skeleton.reset_bone_poses()
		player.play(clip)
		player.advance(0)
		var samples := maxi(2, ceili(animation.length * 60.0) + 1)
		for sample in samples:
			player.seek(minf(animation.length - 0.00001, animation.length * sample / (samples - 1)), true)
			skeleton.force_update_all_bone_transforms()
			for attachment in attachments:
				(attachment as BoneAttachment3D).on_skeleton_update()
			for entry in meshes:
				var node: MeshInstance3D = entry.node
				var to_wrapper := wrapper.global_transform.affine_inverse() * node.global_transform
				var vertices: PackedVector3Array = entry.vertices
				if node.skin != null:
					var palette: Array[Transform3D] = []
					for i in node.skin.get_bind_count():
						palette.append(skeleton.get_bone_global_pose(skeleton.find_bone(node.skin.get_bind_name(i))) * node.skin.get_bind_pose(i))
					var bones: PackedInt32Array = entry.bones
					var weights: PackedFloat32Array = entry.weights
					var influences := bones.size() / vertices.size()
					for i in vertices.size():
						var p := Vector3.ZERO
						for j in influences:
							var w := weights[i * influences + j]
							if w != 0.0:
								p += (palette[bones[i * influences + j]] * vertices[i]) * w
						p = to_wrapper * p
						lo = lo.min(p)
						hi = hi.max(p)
				else:
					for vertex in vertices:
						var p := to_wrapper * vertex
						lo = lo.min(p)
						hi = hi.max(p)
	wrapper.queue_free()
	var file_path := ProjectSettings.globalize_path(path)
	var text := FileAccess.get_file_as_string(file_path)
	var line := RegEx.create_from_string("metadata/framing_aabb = AABB\\(([^)]*)\\)")
	var found := line.search(text)
	var v := Array(found.get_string(1).split(",")).map(func(x): return float(x))
	var old_lo := Vector3(v[0], v[1], v[2])
	var old_hi := old_lo + Vector3(v[3], v[4], v[5])
	var margin := Vector3.ONE * 0.02
	var new_lo := Vector3(minf(old_lo.x, lo.x - margin.x), minf(old_lo.y, lo.y - margin.y), minf(old_lo.z, lo.z - margin.z))
	var new_hi := Vector3(maxf(old_hi.x, hi.x + margin.x), maxf(old_hi.y, hi.y + margin.y), maxf(old_hi.z, hi.z + margin.z))
	var size := new_hi - new_lo
	text = text.replace(found.get_string(0), "metadata/framing_aabb = AABB(%s, %s, %s, %s, %s, %s)" % [
		snappedf(new_lo.x, 0.0001), snappedf(new_lo.y, 0.0001), snappedf(new_lo.z, 0.0001),
		snappedf(size.x, 0.0001), snappedf(size.y, 0.0001), snappedf(size.z, 0.0001)])
	var out := FileAccess.open(file_path, FileAccess.WRITE)
	out.store_string(text)
	out.close()
	return {"poses_min": [lo.x, lo.y, lo.z], "poses_max": [hi.x, hi.y, hi.z],
		"previous_min": [old_lo.x, old_lo.y, old_lo.z], "previous_max": [old_hi.x, old_hi.y, old_hi.z],
		"framing_min": [new_lo.x, new_lo.y, new_lo.z], "framing_max": [new_hi.x, new_hi.y, new_hi.z]}


func write_library(path: String, character: String, library: Dictionary) -> void:
	var file_path := ProjectSettings.globalize_path(path)
	var text := FileAccess.get_file_as_string(file_path)
	var header_end := text.find("[node name=")
	var head := text.substr(0, header_end)
	var tail := text.substr(header_end)
	# Drop the previous Animation and AnimationLibrary sub-resources.
	var cleaned := RegEx.create_from_string("\\[sub_resource type=\"(Animation|AnimationLibrary)\" id=\"[^\"]+\"\\]\\n(?:(?!\\n\\[)[\\s\\S])*\\n\\n")
	head = cleaned.sub(head, "", true)
	var blocks := ""
	var data := ""
	var names := library.keys()
	names.sort()
	var temp := OS.get_user_data_dir().path_join("ual-retarget")
	DirAccess.make_dir_recursive_absolute(temp)
	for name: String in names:
		var id := "Animation_ual_%s" % name
		var tres := temp.path_join("%s-%s.tres" % [character, name])
		ResourceSaver.save(library[name], tres)
		var body := FileAccess.get_file_as_string(tres)
		body = body.substr(body.find("[resource]") + "[resource]".length()).strip_edges()
		blocks += "[sub_resource type=\"Animation\" id=\"%s\"]\n%s\n\n" % [id, body]
		data += "&\"%s\": SubResource(\"%s\"),\n" % [name, id]
	var library_id := "AnimationLibrary_ual"
	blocks += "[sub_resource type=\"AnimationLibrary\" id=\"%s\"]\n_data = {\n%s}\n\n" % [library_id, data.trim_suffix(",\n") + "\n"]
	var library_ref := RegEx.create_from_string("libraries/ = SubResource\\(\"[^\"]+\"\\)")
	tail = library_ref.sub(tail, "libraries/ = SubResource(\"%s\")" % library_id)
	var out := FileAccess.open(file_path, FileAccess.WRITE)
	out.store_string(head + blocks + tail)
	out.close()


# CPU skinning of a subset of body vertices to find the lowest posed point.
class SkinnedPoints:
	var vertices := PackedVector3Array()
	var bones := PackedInt32Array()
	var weights := PackedFloat32Array()
	var binds: Array[Transform3D] = []
	var bind_bones := PackedInt32Array()
	var influences := 4
	var dominant := PackedInt32Array()
	var panels := {}

	func _init(body: MeshInstance3D, skeleton: Skeleton3D) -> void:
		var arrays := body.mesh.surface_get_arrays(0)
		var all_vertices: PackedVector3Array = arrays[Mesh.ARRAY_VERTEX]
		var all_bones: PackedInt32Array = arrays[Mesh.ARRAY_BONES]
		var all_weights: PackedFloat32Array = arrays[Mesh.ARRAY_WEIGHTS]
		influences = all_bones.size() / all_vertices.size()
		# Low vertices decide the floor; keep every vertex under 0.6 m at rest,
		# every cloth-panel vertex and a sparse sample of the rest.
		var panel_binds := {}
		for i in body.skin.get_bind_count():
			var bound := body.skin.get_bind_bone(i)
			bound = bound if bound >= 0 else skeleton.find_bone(body.skin.get_bind_name(i))
			var bound_name := skeleton.get_bone_name(bound)
			if bound_name.begins_with("Coat_") or bound_name.begins_with("Cloak_"):
				panel_binds[i] = true
		for i in all_vertices.size():
			var heaviest := 0
			for j in influences:
				if all_weights[i * influences + j] > all_weights[i * influences + heaviest]:
					heaviest = j
			if all_vertices[i].y < 0.6 or i % 7 == 0 or panel_binds.has(all_bones[i * influences + heaviest]):
				vertices.append(all_vertices[i])
				var best := 0
				for j in influences:
					bones.append(all_bones[i * influences + j])
					weights.append(all_weights[i * influences + j])
					if all_weights[i * influences + j] > all_weights[i * influences + best]:
						best = j
				dominant.append(all_bones[i * influences + best])
		for i in body.skin.get_bind_count():
			binds.append(body.skin.get_bind_pose(i))
			var bone := body.skin.get_bind_bone(i)
			bind_bones.append(bone if bone >= 0 else skeleton.find_bone(body.skin.get_bind_name(i)))
			var name := skeleton.get_bone_name(bind_bones[i])
			if name.begins_with("Coat_") or name.begins_with("Cloak_"):
				panels[i] = bind_bones[i]

	# Lowest vertex of the body without cloth panels (only = -1), or of one
	# panel bone (only = skeleton bone index).
	func min_y(global_pose: Array[Transform3D], only := -2) -> float:
		var palette: Array[Transform3D] = []
		for i in binds.size():
			palette.append(global_pose[bind_bones[i]] * binds[i])
		var lowest := INF
		for i in vertices.size():
			var owner := dominant[i]
			if only == -1 and panels.has(owner) or only >= 0 and (not panels.has(owner) or panels[owner] != only):
				continue
			var p := Vector3.ZERO
			for j in influences:
				var w := weights[i * influences + j]
				if w != 0.0:
					p += (palette[bones[i * influences + j]] * vertices[i]) * w
			lowest = minf(lowest, p.y)
		return lowest


# Secondary bones the source rig does not have. Tank_Back keeps its rest pose.
# Coat (hips) and cloak (chest) panels mostly keep their rest hang in world
# space, so torso bends do not flip them, and then swing with the thigh on their
# side (the back cloak with whichever thigh is further back) so legs never pass
# through them.
class Extras:
	var skeleton: Skeleton3D
	var rest: Array[Transform3D]
	var rest_world := {}
	var thigh := {}

	func _init(target: Skeleton3D, target_rest: Array[Transform3D], rest_global: Array[Transform3D]) -> void:
		skeleton = target
		rest = target_rest
		for bone in target.get_bone_count():
			rest_world[bone] = rest_global[bone].basis.get_rotation_quaternion()
		thigh = {"L": target.find_bone("UpperLeg_L"), "R": target.find_bone("UpperLeg_R")}

	func swing(side: String, locals: Array[Transform3D]) -> Quaternion:
		# Thigh rotation relative to its rest in the hips frame (a fall that
		# rotates the whole body is not a leg swing), capped at 40 degrees.
		var bone: int = thigh[side]
		var q := locals[bone].basis.get_rotation_quaternion() * rest[bone].basis.get_rotation_quaternion().inverse()
		var angle := q.get_angle()
		if angle > deg_to_rad(40.0):
			q = Quaternion.IDENTITY.slerp(q, deg_to_rad(40.0) / angle)
		return q

	func forward(q: Quaternion) -> float:
		# Positive when the thigh swings forward (+Z, the rig's front).
		return (q * Vector3.DOWN).z

	func local_rotation(bone: int, locals: Array[Transform3D], world_rot: Dictionary, parent_rot: Quaternion) -> Quaternion:
		var name := skeleton.get_bone_name(bone)
		var rest_local := rest[bone].basis.get_rotation_quaternion()
		var inherited: Quaternion = parent_rot * rest_local
		var hang: Quaternion = rest_world[bone]
		var world := inherited
		if name.begins_with("Coat_") or name.begins_with("Cloak_"):
			# Upright: keep the rest flare and mostly hang in world space.
			# Fallen: lie flat along the body (no flare into the floor).
			var upright := maxf(0.0, (parent_rot * Vector3.UP).dot(Vector3.UP))
			var flat: Quaternion = parent_rot * (Quaternion(rest[bone].basis.y.normalized(), Vector3.DOWN) * rest_local)
			var keep := (0.5 if name.begins_with("Coat_") else 0.7) * upright * upright
			world = flat.slerp(inherited, upright).slerp(hang, keep)
			var s: Quaternion
			if name == "Cloak_Back":
				var l := swing("L", locals)
				var r := swing("R", locals)
				s = l if forward(l) < forward(r) else r
				s = Quaternion.IDENTITY.slerp(s, 0.45 if forward(s) < 0 else 0.15)
			else:
				var side := "L" if name.ends_with("L") else "R"
				var raw := swing(side, locals)
				var front := not (name.begins_with("Coat_B"))
				var k := 0.85 if (forward(raw) > 0) == front else 0.35
				if name.begins_with("Cloak_"):
					k = 0.6
				s = Quaternion.IDENTITY.slerp(raw, k)
			# Swing is expressed in the hips frame; rotate it into world space.
			var hips_rot: Quaternion = world_rot[skeleton.find_bone("Hips")]
			world = (hips_rot * s * hips_rot.inverse()) * world
		return parent_rot.inverse() * world
