# Changelog

## 1.1.0 - 2026-06-27
- Unity 6 / URP 17 package source: clustered light-loop shader keywords and reflection-probe variants.
- Texture import hardened for Unity 6 async import and filename-token linear/normal classification.
- `HeightBlendContrast` default kept at 1.0 for Unity 2022 visual parity; higher values can be applied per material.
- CS2 light brightness reads modern lumens/candelas before legacy brightness so point/spot lights do not import too dark.
- Inferno `agg_c02442_0` floor repair is importer-persistent: keep the floor_03 texture set and apply only scalar/color envblend tuning on the vertex-power clone.

## 1.0.1
- Initial UPM-packaged release.
