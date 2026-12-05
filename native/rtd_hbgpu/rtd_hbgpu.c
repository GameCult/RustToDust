#include "rtd_hbgpu.h"

#include "hb.h"
#include "hb-gpu.h"
#include "hb-ot.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

struct rtd_hb_font {
    hb_face_t* face;
    hb_font_t* font;
    hb_buffer_t* buf;
    hb_gpu_draw_t* draw;
};

static void fill_extents(const hb_glyph_extents_t* ext, rtd_hb_extents* out_ext) {
    if (!out_ext) return;
    out_ext->min_x = ext->x_bearing;
    out_ext->max_y = ext->y_bearing;
    out_ext->max_x = ext->x_bearing + ext->width;
    out_ext->min_y = ext->y_bearing + ext->height;
}

static int32_t finalize_draw_blob(
    hb_gpu_draw_t* draw,
    int16_t* out_rgba16i,
    uint32_t cap_texels,
    rtd_hb_extents* out_ext)
{
    hb_glyph_extents_t hb_ext;
    memset(&hb_ext, 0, sizeof(hb_ext));

    hb_blob_t* blob = hb_gpu_draw_encode(draw, &hb_ext);
    if (!blob) {
        return -1;
    }

    unsigned int byte_len = 0;
    const char* data = hb_blob_get_data(blob, &byte_len);
    fill_extents(&hb_ext, out_ext);

    if (byte_len == 0) {
        hb_gpu_draw_recycle_blob(draw, blob);
        return 0;
    }

    if ((byte_len & 7u) != 0u) {
        hb_gpu_draw_recycle_blob(draw, blob);
        return -1;
    }

    uint32_t texels = byte_len >> 3u;
    if (texels > cap_texels || !out_rgba16i) {
        hb_gpu_draw_recycle_blob(draw, blob);
        return -(int32_t)texels;
    }

    memcpy(out_rgba16i, data, byte_len);
    hb_gpu_draw_recycle_blob(draw, blob);
    return (int32_t)texels;
}

RTD_HBGPU_API const char* rtd_hb_version_string(void) {
    return hb_version_string();
}

RTD_HBGPU_API const char* rtd_hb_shader_source(uint32_t stage, uint32_t kind) {
    hb_gpu_shader_stage_t hb_stage;
    if (stage == RTD_HB_STAGE_VERTEX) {
        hb_stage = HB_GPU_SHADER_STAGE_VERTEX;
    } else if (stage == RTD_HB_STAGE_FRAGMENT) {
        hb_stage = HB_GPU_SHADER_STAGE_FRAGMENT;
    } else {
        return NULL;
    }

    if (kind == RTD_HB_SHADER_SHARED) {
        return hb_gpu_shader_source(hb_stage, HB_GPU_SHADER_LANG_GLSL);
    }
    if (kind == RTD_HB_SHADER_DRAW) {
        return hb_gpu_draw_shader_source(hb_stage, HB_GPU_SHADER_LANG_GLSL);
    }
    return NULL;
}

RTD_HBGPU_API rtd_hb_font* rtd_hb_font_create(
    const uint8_t* ttf,
    uint32_t len,
    uint32_t face_index,
    rtd_hb_font_metrics* out_metrics)
{
    if (!ttf || len == 0) return NULL;

    hb_blob_t* blob = hb_blob_create((const char*)ttf, len, HB_MEMORY_MODE_DUPLICATE, NULL, NULL);
    if (!blob || hb_blob_get_length(blob) == 0) {
        if (blob) hb_blob_destroy(blob);
        return NULL;
    }

    hb_face_t* face = hb_face_create(blob, face_index);
    hb_blob_destroy(blob);
    if (!face || face == hb_face_get_empty()) {
        if (face) hb_face_destroy(face);
        return NULL;
    }

    hb_font_t* font = hb_font_create(face);
    hb_buffer_t* buf = hb_buffer_create();
    hb_gpu_draw_t* draw = hb_gpu_draw_create_or_fail();
    if (!font || !buf || !draw) {
        if (draw) hb_gpu_draw_destroy(draw);
        if (buf) hb_buffer_destroy(buf);
        if (font) hb_font_destroy(font);
        hb_face_destroy(face);
        return NULL;
    }

    rtd_hb_font* out = (rtd_hb_font*)calloc(1, sizeof(rtd_hb_font));
    if (!out) {
        hb_gpu_draw_destroy(draw);
        hb_buffer_destroy(buf);
        hb_font_destroy(font);
        hb_face_destroy(face);
        return NULL;
    }

    out->face = face;
    out->font = font;
    out->buf = buf;
    out->draw = draw;

    if (out_metrics) {
        hb_font_extents_t fe;
        memset(&fe, 0, sizeof(fe));
        hb_font_get_h_extents(font, &fe);
        out_metrics->upem = (int32_t)hb_face_get_upem(face);
        out_metrics->ascender = fe.ascender;
        out_metrics->descender = fe.descender;
        out_metrics->line_gap = fe.line_gap;
    }

    return out;
}

RTD_HBGPU_API rtd_hb_font* rtd_hb_font_create_variant(
    const rtd_hb_font* base_font,
    float wght,
    float wdth,
    float slnt)
{
    if (!base_font || !base_font->face) return NULL;

    hb_face_t* face = hb_face_reference(base_font->face);
    hb_font_t* font = hb_font_create(face);
    hb_buffer_t* buf = hb_buffer_create();
    hb_gpu_draw_t* draw = hb_gpu_draw_create_or_fail();
    if (!font || !buf || !draw) {
        if (draw) hb_gpu_draw_destroy(draw);
        if (buf) hb_buffer_destroy(buf);
        if (font) hb_font_destroy(font);
        hb_face_destroy(face);
        return NULL;
    }

    hb_variation_t vars[3] = {
        { HB_TAG('w', 'g', 'h', 't'), wght },
        { HB_TAG('w', 'd', 't', 'h'), wdth },
        { HB_TAG('s', 'l', 'n', 't'), slnt }
    };
    hb_font_set_variations(font, vars, 3);

    rtd_hb_font* out = (rtd_hb_font*)calloc(1, sizeof(rtd_hb_font));
    if (!out) {
        hb_gpu_draw_destroy(draw);
        hb_buffer_destroy(buf);
        hb_font_destroy(font);
        hb_face_destroy(face);
        return NULL;
    }

    out->face = face;
    out->font = font;
    out->buf = buf;
    out->draw = draw;
    return out;
}

RTD_HBGPU_API void rtd_hb_font_destroy(rtd_hb_font* f) {
    if (!f) return;
    if (f->draw) hb_gpu_draw_destroy(f->draw);
    if (f->buf) hb_buffer_destroy(f->buf);
    if (f->font) hb_font_destroy(f->font);
    if (f->face) hb_face_destroy(f->face);
    free(f);
}

RTD_HBGPU_API uint32_t rtd_hb_shape_utf16(
    rtd_hb_font* f,
    const uint16_t* utf16,
    uint32_t char_len,
    uint32_t feature_flags,
    rtd_hb_shaped_glyph* out,
    uint32_t cap)
{
    if (!f || !f->font || !f->buf) return 0;
    if (char_len == 0 || !utf16) return 0;

    hb_buffer_clear_contents(f->buf);
    hb_buffer_add_utf16(f->buf, utf16, (int)char_len, 0, (int)char_len);
    hb_buffer_guess_segment_properties(f->buf);

    hb_feature_t feats[2] = {
        { HB_TAG('c', 'a', 'l', 't'), (feature_flags & RTD_HB_FEAT_CALT) ? 1u : 0u, HB_FEATURE_GLOBAL_START, HB_FEATURE_GLOBAL_END },
        { HB_TAG('l', 'i', 'g', 'a'), (feature_flags & RTD_HB_FEAT_LIGA) ? 1u : 0u, HB_FEATURE_GLOBAL_START, HB_FEATURE_GLOBAL_END }
    };
    hb_shape(f->font, f->buf, feats, 2);

    unsigned int count = 0;
    const hb_glyph_info_t* infos = hb_buffer_get_glyph_infos(f->buf, &count);
    const hb_glyph_position_t* pos = hb_buffer_get_glyph_positions(f->buf, &count);

    if (out && cap > 0) {
        uint32_t to_copy = count < cap ? count : cap;
        for (uint32_t i = 0; i < to_copy; i++) {
            out[i].glyph_id  = infos[i].codepoint;
            out[i].cluster   = infos[i].cluster;
            out[i].x_advance = pos[i].x_advance;
            out[i].y_advance = pos[i].y_advance;
            out[i].x_offset  = pos[i].x_offset;
            out[i].y_offset  = pos[i].y_offset;
        }
    }

    return count;
}

RTD_HBGPU_API int32_t rtd_hb_encode_glyph(
    rtd_hb_font* f,
    uint32_t glyph_id,
    int16_t* out_rgba16i,
    uint32_t cap_texels,
    rtd_hb_extents* out_ext)
{
    if (!f || !f->font || !f->draw) return -1;

    hb_gpu_draw_clear(f->draw);
    hb_gpu_draw_glyph(f->draw, f->font, glyph_id);
    return finalize_draw_blob(f->draw, out_rgba16i, cap_texels, out_ext);
}

RTD_HBGPU_API int32_t rtd_hb_encode_path(
    uint32_t design_upem,
    const uint8_t* verbs,
    uint32_t n_verbs,
    const float* args,
    uint32_t n_args,
    int16_t* out_rgba16i,
    uint32_t cap_texels,
    rtd_hb_extents* out_ext)
{
    if (!verbs || n_verbs == 0 || design_upem == 0) return -1;

    hb_gpu_draw_t* draw = hb_gpu_draw_create_or_fail();
    if (!draw) return -1;

    hb_gpu_draw_set_scale(draw, (int)design_upem, (int)design_upem);
    hb_draw_funcs_t* dfuncs = hb_gpu_draw_get_funcs(draw);
    hb_draw_state_t st = HB_DRAW_STATE_DEFAULT;

    uint32_t arg_idx = 0;
    for (uint32_t i = 0; i < n_verbs; i++) {
        switch (verbs[i]) {
            case RTD_HB_VERB_MOVE:
                if (arg_idx + 2u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                hb_draw_move_to(dfuncs, draw, &st, args[arg_idx], args[arg_idx + 1]);
                arg_idx += 2u;
                break;

            case RTD_HB_VERB_LINE_TO:
                if (arg_idx + 2u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                hb_draw_line_to(dfuncs, draw, &st, args[arg_idx], args[arg_idx + 1]);
                arg_idx += 2u;
                break;

            case RTD_HB_VERB_QUAD_TO:
                if (arg_idx + 4u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                hb_draw_quadratic_to(dfuncs, draw, &st,
                    args[arg_idx], args[arg_idx + 1],
                    args[arg_idx + 2], args[arg_idx + 3]);
                arg_idx += 4u;
                break;

            case RTD_HB_VERB_CUBIC_TO:
                if (arg_idx + 6u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                hb_draw_cubic_to(dfuncs, draw, &st,
                    args[arg_idx], args[arg_idx + 1],
                    args[arg_idx + 2], args[arg_idx + 3],
                    args[arg_idx + 4], args[arg_idx + 5]);
                arg_idx += 6u;
                break;

            case RTD_HB_VERB_CLOSE:
                hb_draw_close_path(dfuncs, draw, &st);
                break;

            case RTD_HB_VERB_LINE:
                if (arg_idx + 7u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                hb_draw_line(dfuncs, draw, &st,
                    args[arg_idx], args[arg_idx + 1], args[arg_idx + 2],
                    args[arg_idx + 3], args[arg_idx + 4], args[arg_idx + 5],
                    args[arg_idx + 6] >= 0.5f ? HB_DRAW_LINE_CAP_SQUARE : HB_DRAW_LINE_CAP_BUTT);
                arg_idx += 7u;
                break;

            case RTD_HB_VERB_RECT: {
                if (arg_idx + 5u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                float sw = args[arg_idx + 4];
                if (sw < 0.0f) sw = NAN;
                hb_draw_rectangle(dfuncs, draw, &st,
                    args[arg_idx], args[arg_idx + 1],
                    args[arg_idx + 2], args[arg_idx + 3], sw);
                arg_idx += 5u;
                break;
            }

            case RTD_HB_VERB_CIRCLE: {
                if (arg_idx + 4u > n_args || !args) { hb_gpu_draw_destroy(draw); return -1; }
                float sw = args[arg_idx + 3];
                if (sw < 0.0f) sw = NAN;
                hb_draw_circle(dfuncs, draw, &st,
                    args[arg_idx], args[arg_idx + 1],
                    args[arg_idx + 2], sw);
                arg_idx += 4u;
                break;
            }

            default:
                hb_gpu_draw_destroy(draw);
                return -1;
        }
    }

    int32_t res = finalize_draw_blob(draw, out_rgba16i, cap_texels, out_ext);
    hb_gpu_draw_destroy(draw);
    return res;
}
