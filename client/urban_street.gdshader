shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform sampler2D delta_height_tex : filter_linear, repeat_disable;
uniform sampler2D delta_albedo_tex : source_color, filter_linear, repeat_disable;
uniform float tile_origin_x = 0.0;
uniform float tile_origin_z = 0.0;
uniform float tile_size = 192.0;
uniform float inner_span = 384.0;
uniform float tex_size = 388.0;
uniform float gutter_center = 2.5;

global uniform vec4 rtd_weather_surface;

varying vec3 v_world_pos;
varying vec2 v_uv;
varying vec2 v_uv_baked;
varying flat int v_surf;
varying flat int v_feat;
varying float v_ao;
varying float v_half_width;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float value_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x),
		mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x),
		u.y
	);
}

vec2 to_baked_uv(vec2 world_xz) {
	vec2 tile_uv = clamp((world_xz - vec2(tile_origin_x, tile_origin_z)) / tile_size, vec2(0.0), vec2(1.0));
	return (tile_uv * inner_span + gutter_center) / tex_size;
}

void vertex() {
	v_surf = int(floor(COLOR.r * 255.0 + 0.5));
	v_feat = int(floor(COLOR.g * 255.0 + 0.5));
	v_ao = clamp(COLOR.b, 0.0, 1.0);
	v_half_width = max(1.0, floor(COLOR.a * 255.0 + 0.5) * 0.1);
	v_uv = UV;

	vec3 wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_uv_baked = to_baked_uv(wp.xz);

	if (v_surf != 7) {
		float delta_h = textureLod(delta_height_tex, v_uv_baked, 0.0).r;
		if (abs(delta_h) > 0.005) {
			VERTEX.y += delta_h;
			wp.y += delta_h;
		}
	}
	v_world_pos = wp;
}

void fragment() {
	float u_m = v_uv.x;
	float v_m = v_uv.y;
	float w_road = v_half_width;

	// Stadium pitch chalk lines overlay (surfaceClass == 7)
	if (v_surf == 7) {
		// u_m in [0..105], v_m in [-34..34]
		float half_l = 52.5;
		float u_rel = u_m - half_l;
		float lw = 0.14;
		float line = 0.0;
		// Touchlines & goal lines
		line = max(line, 1.0 - step(lw, abs(abs(u_rel) - half_l)));
		line = max(line, 1.0 - step(lw, abs(abs(v_m) - w_road)));
		// Halfway line
		line = max(line, 1.0 - step(lw, abs(u_rel)));
		// Center circle (r = 9.15m) & center spot
		float r_c = length(vec2(u_rel, v_m));
		line = max(line, 1.0 - step(lw, abs(r_c - 9.15)));
		line = max(line, 1.0 - step(0.32, r_c));
		// Penalty boxes (16.5m deep, 40.3m wide -> half 20.15m)
		float au = abs(u_rel);
		float av = abs(v_m);
		if (au >= half_l - 16.5 - lw && au <= half_l && av <= 20.15 + lw) {
			line = max(line, 1.0 - step(lw, abs(au - (half_l - 16.5))));
			line = max(line, 1.0 - step(lw, abs(av - 20.15)));
		}
		// Goal areas (5.5m deep, 18.3m wide -> half 9.15m)
		if (au >= half_l - 5.5 - lw && au <= half_l && av <= 9.15 + lw) {
			line = max(line, 1.0 - step(lw, abs(au - (half_l - 5.5))));
			line = max(line, 1.0 - step(lw, abs(av - 9.15)));
		}
		if (line < 0.5) {
			discard;
		}
		ALBEDO = vec3(0.86, 0.86, 0.83);
		ROUGHNESS = 0.90;
		METALLIC = 0.0;
	} else {
		float agg = value_noise(v_world_pos.xz * 3.5);
		float grit = hash21(floor(v_world_pos.xz * 12.0));
		vec3 alb = vec3(0.06, 0.062, 0.068);
		float rough = 0.84;
		float metal = 0.02;

		if (v_surf == 0) {
			// Crowned Swiss Asphalt
			float tire_wear = smoothstep(0.35, 0.85, abs(v_m / max(1.5, w_road)));
			alb = vec3(0.052, 0.055, 0.062) * mix(0.88, 1.12, agg) * mix(0.92, 1.04, grit);
			alb *= mix(1.0, 0.90, tire_wear * 0.5);
			rough = mix(0.76, 0.88, agg);

			if ((v_feat & 16) != 0 && (v_feat & 3) == 0 && abs(v_m) < 0.075 && fract(u_m / 9.0) < 0.38) {
				alb = vec3(0.76, 0.76, 0.73);
				rough = 0.64;
			}
			if ((v_feat & 32) != 0 && abs(abs(v_m) - (w_road - 0.18)) < 0.07) {
				alb = vec3(0.76, 0.76, 0.73);
				rough = 0.64;
			}
		} else if (v_surf == 1 || v_surf == 4) {
			// Old Town & Plaza radial fan cobblestone pavés
			float fan_w = 1.15;
			vec2 fuv = vec2(u_m, v_m);
			float cell_x = floor(fuv.x / fan_w);
			float local_x = mod(fuv.x, fan_w) - fan_w * 0.5;
			float arch_r = length(vec2(local_x, mod(fuv.y + cell_x * 0.55, fan_w) - 0.15));
			float ring = floor(arch_r / 0.14);
			float ang = atan(local_x, max(0.05, mod(fuv.y + cell_x * 0.55, fan_w) - 0.15));
			float stone_idx = floor((ang + 1.6) * (ring + 2.0) * 1.35);
			float seam_r = smoothstep(0.0, 0.14, fract(arch_r / 0.14)) * (1.0 - smoothstep(0.86, 1.0, fract(arch_r / 0.14)));
			float seam_a = smoothstep(0.0, 0.14, fract((ang + 1.6) * (ring + 2.0) * 1.35));
			float mortar = seam_r * seam_a;
			float stone_var = hash21(vec2(stone_idx + cell_x * 13.0, ring));
			vec3 paves_col = mix(vec3(0.11, 0.10, 0.095), vec3(0.21, 0.19, 0.17), stone_var);
			if (v_surf == 4) {
				paves_col = mix(vec3(0.14, 0.12, 0.105), vec3(0.25, 0.21, 0.18), stone_var);
			}
			alb = mix(vec3(0.04, 0.038, 0.035), paves_col, mortar) * mix(0.92, 1.08, agg);
			rough = mix(0.94, 0.72, mortar);
		} else if (v_surf == 2) {
			// Granite Sidewalk Slabs
			float slab_u = smoothstep(0.0, 0.04, fract(u_m / 1.25));
			float slab_v = smoothstep(0.0, 0.04, fract((abs(v_m) - w_road) / 0.90));
			float slab_tint = mix(0.92, 1.06, hash21(vec2(floor(u_m / 1.25), floor(v_m / 0.9))));
			alb = vec3(0.22, 0.21, 0.19) * slab_tint * mix(0.92, 1.08, agg) * mix(0.68, 1.0, slab_u * slab_v);
			rough = 0.85;
		} else if (v_surf == 3) {
			// Dressed Granite Curbstone (0.12m rise)
			float joint = smoothstep(0.0, 0.05, fract(u_m / 1.0));
			float curb_tint = mix(0.90, 1.08, hash21(vec2(floor(u_m), 7.0)));
			alb = vec3(0.28, 0.27, 0.25) * curb_tint * mix(0.62, 1.0, joint);
			rough = 0.78;
		} else if (v_surf == 5) {
			// SBB Crushed Granite Rail Ballast
			float gravel = hash21(floor(v_world_pos.xz * 7.0));
			alb = mix(vec3(0.075, 0.072, 0.070), vec3(0.16, 0.155, 0.15), gravel);
			rough = 0.96;
		} else if (v_surf == 6) {
			// SBB Steel Rails (1.435m standard gauge) + Sleepers (0.60m pitch)
			float gravel = hash21(floor(v_world_pos.xz * 7.0));
			alb = mix(vec3(0.075, 0.072, 0.070), vec3(0.15, 0.145, 0.14), gravel);
			rough = 0.95;
			float sleeper_f = fract(u_m / 0.60);
			if (sleeper_f < 0.38 && abs(v_m) < 1.10) {
				alb = vec3(0.08, 0.055, 0.038) * mix(0.85, 1.12, agg);
				rough = 0.92;
			}
			float rail_d = abs(abs(v_m) - 0.718);
			if (rail_d < 0.065) {
				alb = rail_d < 0.035 ? vec3(0.54, 0.56, 0.60) : vec3(0.22, 0.15, 0.10);
				metal = rail_d < 0.035 ? 0.88 : 0.35;
				rough = rail_d < 0.035 ? 0.26 : 0.68;
			}
		}

		// Swiss Road Markings (#F6C324 yellow crosswalks & bus zigzags, #1E5AA8 blue zone bays)
		if ((v_surf == 0 || v_surf == 1 || v_surf == 4) && (v_feat & 64) == 0) {
			vec3 swiss_yellow = vec3(0.913, 0.539, 0.018);
			vec3 swiss_blue = vec3(0.014, 0.105, 0.390);
			if ((v_feat & 3) != 0 && abs(v_m) < (w_road - 0.20)) {
				// Discrete 3.5m longitudinal zebra crosswalk band + crisp transverse white stop bar
				if (u_m >= 0.15 && u_m <= 3.65 && abs(v_m) < (w_road - 0.25)) {
					if (fract(v_m * 1.15) < 0.52) {
						alb = mix(alb, swiss_yellow, 0.94);
						rough = 0.60;
					}
				} else if (u_m >= 3.80 && u_m <= 3.98) {
					alb = mix(alb, vec3(0.84, 0.84, 0.81), 0.94);
					rough = 0.62;
				}
			}
			if ((v_feat & 4) != 0) {
				// PostAuto yellow zigzag along bus bay
				float zig_lat = (w_road - 0.85) + 0.42 * (abs(fract(u_m * 0.38) * 2.0 - 1.0) - 0.5);
				if (abs(abs(v_m) - zig_lat) < 0.13) {
					alb = mix(alb, swiss_yellow, 0.94);
					rough = 0.60;
				}
			}
			if ((v_feat & 8) != 0 && (v_feat & 7) == 0) {
				// Blue zone parking bay lines along right curb
				float bay_inner = w_road - 1.85;
				if (v_m > bay_inner - 0.08 && v_m < w_road - 0.15) {
					float on_line = step(abs(v_m - bay_inner), 0.08);
					if (fract(u_m / 5.2) < 0.035) {
						on_line = 1.0;
					}
					if (on_line > 0.5) {
						alb = mix(alb, swiss_blue, 0.92);
						rough = 0.62;
					}
				}
			}
		}

		// Apply live crater scorch & blast fracture from TerrainRenderer delta textures
		vec4 mat = texture(delta_height_tex, v_uv_baked);
		float scorch = clamp(mat.b, 0.0, 1.0);
		if (mat.r < -0.05 || scorch > 0.05) {
			vec3 delta_alb = texture(delta_albedo_tex, v_uv_baked).rgb;
			float pit_mask = clamp(-mat.r * 1.8, 0.0, 1.0);
			alb = mix(alb, delta_alb * 0.85, pit_mask * 0.82);
			alb *= (1.0 - 0.45 * scorch);
			rough = mix(rough, 0.96, max(pit_mask, scorch));
			metal *= (1.0 - max(pit_mask, scorch));
		}

		float spec_val = 0.45;
		if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002) {
			float snow_in = clamp(rtd_weather_surface.y, 0.0, 1.0);
			float snow_surf = (v_surf == 2 || v_surf == 3 || v_surf == 4)
				? 0.90
				: ((v_surf == 0) ? (1.0 - smoothstep(0.25, 0.75, abs(v_m / max(1.5, w_road))) * 0.65) * 0.35 : 0.45);
			float snow_n = value_noise(v_world_pos.xz * 0.35 + vec2(5.2, 1.9));
			float snow_amt = clamp(snow_in * snow_surf * smoothstep(0.22, 0.72, snow_n + snow_in * 0.45), 0.0, 1.0);

			float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * (1.0 - snow_amt);
			float puddle = smoothstep(0.50, 0.80, value_noise(v_world_pos.xz * 0.22));
			if (wet > 0.002) {
				alb *= mix(1.0, 0.72, wet);
				rough = mix(rough, mix(0.36, 0.18, puddle), wet);
				spec_val = mix(spec_val, 0.78, wet * puddle);
			}
			if (snow_amt > 0.002) {
				alb = mix(alb, vec3(0.78, 0.82, 0.88), snow_amt * 0.90);
				rough = mix(rough, 0.78, snow_amt);
			}
		}

		ALBEDO = clamp(alb * mix(0.75, 1.02, v_ao), 0.0, 1.0);
		ROUGHNESS = clamp(rough, 0.15, 1.0);
		METALLIC = clamp(metal, 0.0, 1.0);
		SPECULAR = spec_val;
	}
}
