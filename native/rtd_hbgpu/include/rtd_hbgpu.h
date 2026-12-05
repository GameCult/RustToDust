#ifndef RTD_HBGPU_H
#define RTD_HBGPU_H

#include <stdint.h>

#ifdef _WIN32
  #ifdef RTD_HBGPU_EXPORTS
    #define RTD_HBGPU_API __declspec(dllexport)
  #else
    #define RTD_HBGPU_API __declspec(dllimport)
  #endif
#else
  #if defined(__GNUC__) || defined(__clang__)
    #define RTD_HBGPU_API __attribute__((visibility("default")))
  #else
    #define RTD_HBGPU_API
  #endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct rtd_hb_font rtd_hb_font;

typedef struct rtd_hb_font_metrics {
    int32_t upem;
    int32_t ascender;
    int32_t descender;
    int32_t line_gap;
} rtd_hb_font_metrics;

typedef struct rtd_hb_shaped_glyph {
    uint32_t glyph_id;
    uint32_t cluster;
    int32_t x_advance;
    int32_t y_advance;
    int32_t x_offset;
    int32_t y_offset;
} rtd_hb_shaped_glyph;

typedef struct rtd_hb_extents {
    int32_t min_x;
    int32_t min_y;
    int32_t max_x;
    int32_t max_y;
} rtd_hb_extents;

enum {
    RTD_HB_STAGE_VERTEX   = 0,
    RTD_HB_STAGE_FRAGMENT = 1
};

enum {
    RTD_HB_SHADER_SHARED = 0,
    RTD_HB_SHADER_DRAW   = 1
};

enum {
    RTD_HB_FEAT_NONE    = 0,
    RTD_HB_FEAT_CALT    = 1u << 0,
    RTD_HB_FEAT_LIGA    = 1u << 1,
    RTD_HB_FEAT_DEFAULT = RTD_HB_FEAT_CALT | RTD_HB_FEAT_LIGA
};

enum {
    RTD_HB_VERB_MOVE     = 0, /* 2 args: x, y */
    RTD_HB_VERB_LINE_TO  = 1, /* 2 args: x, y */
    RTD_HB_VERB_QUAD_TO  = 2, /* 4 args: cx, cy, x, y */
    RTD_HB_VERB_CUBIC_TO = 3, /* 6 args: c1x, c1y, c2x, c2y, x, y */
    RTD_HB_VERB_CLOSE    = 4, /* 0 args */
    RTD_HB_VERB_LINE     = 5, /* 7 args: x0, y0, w0, x1, y1, w1, cap (0=butt,1=square) */
    RTD_HB_VERB_RECT     = 6, /* 5 args: x, y, w, h, stroke_width (NaN or <0 = filled) */
    RTD_HB_VERB_CIRCLE   = 7  /* 4 args: cx, cy, r, stroke_width (NaN or <0 = filled) */
};

RTD_HBGPU_API const char* rtd_hb_version_string(void);

RTD_HBGPU_API const char* rtd_hb_shader_source(uint32_t stage, uint32_t kind);

RTD_HBGPU_API rtd_hb_font* rtd_hb_font_create(
    const uint8_t* ttf,
    uint32_t len,
    uint32_t face_index,
    rtd_hb_font_metrics* out_metrics);

RTD_HBGPU_API rtd_hb_font* rtd_hb_font_create_variant(
    const rtd_hb_font* base_font,
    float wght,
    float wdth,
    float slnt);

RTD_HBGPU_API void rtd_hb_font_destroy(rtd_hb_font* f);

RTD_HBGPU_API uint32_t rtd_hb_shape_utf16(
    rtd_hb_font* f,
    const uint16_t* utf16,
    uint32_t char_len,
    uint32_t feature_flags,
    rtd_hb_shaped_glyph* out,
    uint32_t cap);

RTD_HBGPU_API int32_t rtd_hb_encode_glyph(
    rtd_hb_font* f,
    uint32_t glyph_id,
    int16_t* out_rgba16i,
    uint32_t cap_texels,
    rtd_hb_extents* out_ext);

RTD_HBGPU_API int32_t rtd_hb_encode_path(
    uint32_t design_upem,
    const uint8_t* verbs,
    uint32_t n_verbs,
    const float* args,
    uint32_t n_args,
    int16_t* out_rgba16i,
    uint32_t cap_texels,
    rtd_hb_extents* out_ext);

#ifdef __cplusplus
}
#endif

#endif /* RTD_HBGPU_H */
