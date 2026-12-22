#version 450

layout(location = 0) in vec3 in_pos;
layout(location = 1) in vec3 in_normal;
layout(location = 2) in vec2 in_uv;
layout(location = 3) in vec4 in_mask; // r=moss, g=cavityAO, b=borderFade, a=skyOpenness

layout(location = 0) out vec3 v_pos;
layout(location = 1) out vec3 v_normal;
layout(location = 2) out vec2 v_uv;
layout(location = 3) out vec4 v_mask;

void main() {
    v_pos = in_pos;
    v_normal = in_normal;
    v_uv = in_uv;
    v_mask = in_mask;
    gl_Position = vec4(in_pos, 1.0);
}
