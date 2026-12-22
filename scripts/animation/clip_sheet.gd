extends SceneTree
# Renders a contact sheet of one wrapper clip: rows are views (game camera at
# 55 degrees, 3/4 front, side), columns are evenly spaced clip phases.
# Usage (needs a rendering window, not --headless):
#   godot --path src/Aetherforge.Client --script <this> -- --character=ally-02-gunner
#         --clip=march --out=<png> [--frames=8] [--cell=220]

var _args := {}


func _initialize() -> void:
	for arg in OS.get_cmdline_user_args():
		var parts := arg.trim_prefix("--").split("=", true, 1)
		_args[parts[0]] = parts[1] if parts.size() > 1 else "true"
	run.call_deferred()


func run() -> void:
	var character: String = _args.get("character", "ally-02-gunner")
	var clip: String = _args.get("clip", "march")
	var columns := int(_args.get("frames", "8"))
	var cell := int(_args.get("cell", "220"))
	var views := [["jogo 55°", Vector3(0, deg_to_rad(-55), 0), 35.0], ["3/4 frente", Vector3(0, deg_to_rad(-12), 0), 35.0],
		["lado", Vector3(0, deg_to_rad(-8), 0), 90.0]]
	var viewport := SubViewport.new()
	viewport.size = Vector2i(cell, cell)
	viewport.own_world_3d = true
	viewport.transparent_bg = false
	viewport.render_target_update_mode = SubViewport.UPDATE_ALWAYS
	root.add_child(viewport)
	var environment := WorldEnvironment.new()
	environment.environment = Environment.new()
	environment.environment.background_mode = Environment.BG_COLOR
	environment.environment.background_color = Color(0.36, 0.33, 0.29)
	environment.environment.ambient_light_source = Environment.AMBIENT_SOURCE_COLOR
	environment.environment.ambient_light_color = Color(0.8, 0.78, 0.74)
	environment.environment.ambient_light_energy = 0.7
	viewport.add_child(environment)
	var sun := DirectionalLight3D.new()
	sun.rotation = Vector3(deg_to_rad(-50), deg_to_rad(30), 0)
	viewport.add_child(sun)
	var floor := MeshInstance3D.new()
	var plane := PlaneMesh.new()
	plane.size = Vector2(6, 6)
	floor.mesh = plane
	viewport.add_child(floor)
	var wrapper := (load("res://Assets/Characters/%s/%s.tscn" % [character, character]) as PackedScene).instantiate() as Node3D
	viewport.add_child(wrapper)
	var player := wrapper.get_node("VisualPivot/Model/AnimationPlayer") as AnimationPlayer
	player.callback_mode_process = AnimationMixer.ANIMATION_CALLBACK_MODE_PROCESS_MANUAL
	player.play(clip, 0)
	var length := player.get_animation(clip).length
	var camera := Camera3D.new()
	camera.projection = Camera3D.PROJECTION_ORTHOGONAL
	camera.size = 2.6
	viewport.add_child(camera)
	camera.make_current()
	var sheet := Image.create(cell * columns, cell * views.size(), false, Image.FORMAT_RGB8)
	for row in views.size():
		var view: Array = views[row]
		var pitch: float = (view[1] as Vector3).y
		var yaw := deg_to_rad(view[2])
		# Character front is -Z; look at it from the front-right.
		var forward := Vector3(sin(yaw), 0, -cos(yaw))
		var target := Vector3(0, 0.95, 0)
		var eye := target + (forward * cos(pitch) + Vector3.UP * -sin(pitch)) * 6.0
		camera.look_at_from_position(eye, target, Vector3.UP)
		for column in columns:
			player.seek(length * column / columns, true, true)
			for attachment in wrapper.find_children("*", "BoneAttachment3D", true, false):
				(attachment as BoneAttachment3D).on_skeleton_update()
			await process_frame
			await RenderingServer.frame_post_draw
			await process_frame
			await RenderingServer.frame_post_draw
			var image := viewport.get_texture().get_image()
			image.convert(Image.FORMAT_RGB8)
			sheet.blit_rect(image, Rect2i(Vector2i.ZERO, image.get_size()), Vector2i(column * cell, row * cell))
	sheet.save_png(_args.get("out", "user://clip_sheet.png"))
	print("CLIP SHEET DONE %s %s %d frames" % [character, clip, columns])
	quit(0)
