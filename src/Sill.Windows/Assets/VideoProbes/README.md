These eight generic 64 by 64 black-frame fixtures test HEVC and AV1 decoding at
8-bit and 10-bit precision with 4:2:0 and 4:4:4 chroma. They contain generated
pixels. HEVC supplementary encoder metadata is removed. No capture, display,
device identifier, file path, or personal measurement is included.

Generation requires FFmpeg 7.1 or later with libx265 and libaom-av1. Encode one
frame from `color=size=64x64:rate=1`, with the requested `yuv420p`, `yuv444p`,
`yuv420p10le`, or `yuv444p10le` pixel format. HEVC uses the corresponding Main
or Main 4:4:4 profile and Annex B output. AV1 uses profile 0 for 4:2:0 or profile
1 for 4:4:4, a keyframe interval of 1, and IVF output. Remove HEVC SEI with
`filter_units=remove_types=39|40`. The application uses these files solely for
decoder checks; receiving video does not require an encoder.
