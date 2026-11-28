# Proveniência e Contrato — Aliados 3D (`GAMELAB-83`)

Assets preparados em **Blender 4.5.10 LTS** a partir dos GLBs estáticos gerados no **Hyper3D Rodin (`Gen-2.5-Medium`)** sobre os conceitos aprovados na **GAMELAB-82**, validados em **Godot .NET 4.7.2 (`gl_compatibility`)** conforme contrato alinhado com a **GAMELAB-64**.

## Origem por personagem

| `character_id` | Papel | Conceito origem (`GAMELAB-82`) | Job Rodin (`GAMELAB-83`) | Fonte editável Blender |
|---|---|---|---|---|
| `ally-01-guard` | Guarda da Caldeira (Tank) | `ally-01-guard-{front,back}-apose.png` + `3q-equipped.png` | `1141492f-7221-43d5-beff-56a8270f0802` | `assets/sources/characters/ally-01-guard/ally-01-guard.blend` |
| `ally-02-gunner` | Pistoleiro (DPS) | `ally-02-gunner-{front,back}-apose.png` + `3q-equipped.png` | `af62cec3-34d2-47c8-a088-8131f6cdf5e5` | `assets/sources/characters/ally-02-gunner/ally-02-gunner.blend` |
| `ally-03-alchemist` | Alquimista do Éter (Suporte) | `ally-03-alchemist-{front,back}-apose.png` + `3q-equipped.png` | `7eb81c3a-98f5-4ad5-98cf-3b999fcdfc20` | `assets/sources/characters/ally-03-alchemist/ally-03-alchemist.blend` |

## Contrato dos wrappers (`.tscn`)

- Raiz `Node3D` com transform identidade (escala `1`, pivô entre os pés em `y = 0`), frente canônica em **`-Z`** (rotação única de `180°` em `Y` no filho `VisualPivot` que agrupa rig + equipamentos rígidos) e marcha estritamente no lugar (`Root XZ = 0,000 m`).
- Puramente visuais (`0` nós físicos ou de colisão); domínio preserva raio lógico **`0,35 m`** e distância mínima à parede **`0,45 m`**.
- `metadata/framing_aabb` na raiz contendo corpo e equipamentos em todas as poses e transições usadas.
- Âncoras com `unique_name_in_owner = true`: `%HeadAnchor` fixo em `(0, 2.18, 0)`, `%AimPoint` no osso `Chest`, `%Muzzle` na ponta do rifle/aplicador (e ponta de impacto da marreta no Guarda).
- Equipamentos separados como malhas rígidas em `Props/` anexadas por `BoneAttachment3D`; `LOD1` (`~1.380` tris) incluído ao lado do `LOD0` (`2.816–3.840` tris).
