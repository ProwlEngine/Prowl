# DDS files made from Poly Haven images

Every file here was made with DirectXTex's `texconv` and `texassemble` from two
CC0 (public domain) images from Poly Haven, https://polyhaven.com:

- Coast Sand Rocks 02 by Rob Tuytel (diffuse map), shrunk to 62x45 with an alpha ramp added: `Source.png`.
- The Sky Is On Fire by Greg Zaal and Rico Cilliers (HDRI), shrunk to 58x34.

`Source.png` is kept because the tests compare the 8-bit DDS files with it. The `*.texconv.*`
files are DirectXTex's own decodes of the block-compressed files.
