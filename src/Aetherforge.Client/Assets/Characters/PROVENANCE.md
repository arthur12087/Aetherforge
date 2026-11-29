# Proveniência e Contrato — Aliados 3D (`GAMELAB-83`)

Assets preparados em **Blender 4.5.10 LTS** a partir dos GLBs estáticos PBR gerados no **Hyper3D Rodin (`Gen-2.5-High`, `mesh_mode=Quad`, `quality_override=50000`)** sobre os conceitos aprovados na **GAMELAB-82**, validados em **Godot .NET 4.7.2 (`gl_compatibility`)** conforme contrato alinhado com a **GAMELAB-64**.

## Origem e orçamento por personagem

| `character_id` | Papel | Conceito origem (`GAMELAB-82`) | Job Rodin `Gen-2.5-High` (`GAMELAB-83`) | Fonte High (tris / SHA-256) | LOD0 / LOD1 (tris) | Texturas PBR | Fonte editável Blender |
|---|---|---|---|---|---|---|---|
| `ally-01-guard` | Guarda da Caldeira (Tank) | `ally-01-guard-{front,back}-apose.png` + `3q-equipped.png` | `e7cf2218-0dcc-4deb-9979-694b662368f8` | `91.866` / `ba6dd362…7f39b080` | `20.000` / `3.800` | `2048×2048` (`diffuse`, `orm`, `normal`) + escudo `1024×1024` | `assets/sources/characters/ally-01-guard/ally-01-guard.blend` |
| `ally-02-gunner` | Pistoleiro (DPS) | `ally-02-gunner-{front,back}-apose.png` + `3q-equipped.png` | `eed1b8fb-198e-4270-bb5b-50fb1f4e6fc6` | `95.871` / `492de66c…92bfa68d` | `21.000` / `3.800` | `2048×2048` (`diffuse`, `orm`, `normal`) | `assets/sources/characters/ally-02-gunner/ally-02-gunner.blend` |
| `ally-03-alchemist` | Alquimista do Éter (Suporte) | `ally-03-alchemist-{front,back}-apose.png` + `3q-equipped.png` | `eab1f4a2-ee76-4159-afba-b4a3be5e1b53` | `93.862` / `75b7ed7a…a13d128b` | `17.522` / `3.800` | `2048×2048` (`diffuse`, `orm`, `normal`) | `assets/sources/characters/ally-03-alchemist/ally-03-alchemist.blend` |

## Contrato dos wrappers (`.tscn`)

- Raiz `Node3D` com transform identidade (escala `1`, pivô entre os pés em `y = 0`), frente canônica em **`-Z`** (rotação única de `180°` em `Y` no filho `VisualPivot` que agrupa rig + equipamentos rígidos) e marcha estritamente no lugar (`Root XZ = 0,000 m`).
- Puramente visuais (`0` nós físicos ou de colisão); domínio preserva raio lógico **`0,35 m`** e distância mínima à parede **`0,45 m`**.
- `metadata/framing_aabb` na raiz contendo corpo e equipamentos em todas as poses e transições usadas (medido a `60 Hz` com margem de `2 cm`).
- Âncoras com `unique_name_in_owner = true`: `%HeadAnchor` fixo em `(0, 2.18, 0)`, `%AimPoint` no osso `Chest`, `%Muzzle` na ponta do rifle/aplicador (e ponta de impacto da marreta no Guarda).
- Equipamentos separados como malhas rígidas em `Props/` anexadas por `BoneAttachment3D`; `LOD0` (`17.522–21.000` tris) e `LOD1` (`3.800` tris por aliado) exportados com o mesmo `Skeleton3D`, `0` arestas abertas, `0` não-manifold, `0` triângulos degenerados e normais consistentes.
