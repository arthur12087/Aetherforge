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

## Animações — Universal Animation Library (`GAMELAB-85`)

Os clipes dos três aliados foram substituídos por retargets da **Universal Animation Library** e da **Universal Animation Library 2** (pacotes `[Standard]`) de **Quaternius**, licença **CC0 1.0 Universal** (domínio público, conferida no `License.txt` dos dois pacotes; uso comercial livre, sem atribuição obrigatória). Os pacotes não são versionados: Arthur os anexou na `GAMELAB-64`.

| Pacote | Arquivo usado | SHA-256 do GLB |
|---|---|---|
| `Universal Animation Library[Standard].zip` (anexo `01a227ab-f8ee-788f-a648-f0263968cd14`, zip `cc73fc4e…a537724`) | `Unreal-Godot/UAL1_Standard.glb` | `69591853d817488edaa8fd9bf8fc1d821eaeaf789f8627b3cd23b41c4ed67997` |
| `Universal Animation Library 2[Standard].zip` (anexo `01a227ab-f964-72bf-a318-b3931d6f3b2b`, zip `4008ea20…d5f2a68`) | `Unreal-Godot/UAL2_Standard.glb` | `8cee20ab1bc55130092447e810e26df22dd2803eccc54f52137a7d54d7ab88a8` |

Os clipes são gerados de forma reproduzível por `scripts/Retarget-UAL.ps1` (`scripts/animation/retarget_ual.gd`, Godot 4.7.2 headless), que reescreve só a `AnimationLibrary` e, quando preciso, amplia `framing_aabb`. Regenerar a partir dos wrappers de `8b60b7a` produz arquivos idênticos byte a byte.

| Aliado | Clipe no jogo ← clipe UAL |
|---|---|
| Guarda | `idle` ← `Idle_Shield_Loop`; `march` ← `Jog_Fwd_Loop`; `attack_melee` ← `Sword_Attack`; `attack_melee_b` ← `Sword_Regular_A` (0–0,33 s, frente travada); `shield_brace` ← `Shield_OneShot`; `hurt` ← `Hit_Chest`; `hurt_head` ← `Hit_Head`; `hurt_heavy` ← `Idle_Shield_Break`; `death` ← `Death01` |
| Pistoleiro | `idle` ← `Pistol_Idle_Loop`; `march` ← `Jog_Fwd_Loop` (tronco e braços do `idle`); `attack_ranged` ← `Pistol_Shoot`; `hurt`/`hurt_head` ← `Hit_Chest`/`Hit_Head`; `hurt_heavy` ← `Hit_Chest` a 0,7×; `death` ← `Death01` |
| Alquimista | `idle` ← `Idle_Loop`; `march` ← `Jog_Fwd_Loop`; `attack_ranged` ← `OverhandThrow` (tronco a 55 %); `cast_heal` ← `Spell_Simple_Enter` + `Spell_Simple_Shoot`; `hurt`/`hurt_head` ← `Hit_Chest`/`Hit_Head`; `hurt_heavy` ← `Hit_Chest` a 0,7×; `death` ← `Death01` |

Método: cada osso mapeado (`pelvis`→`Hips`, `spine_01`→`Spine`, `spine_03`→`Chest`, `clavicle_*`→`Shoulder_*` etc.) copia o delta de rotação em espaço de mundo do osso UE depois de alinhar a direção de repouso (A-pose dos aliados × T-pose da UAL). O quadril segue a pelve escalada pelo comprimento da perna; todo clipe fica no lugar em XZ; o vértice mais baixo do corpo é plantado 1 cm acima do piso por quadro; a marcha usa 0,8× com 60 % da amplitude das pernas (passada de 2,36–2,45 m/s contra 2,4 m/s do domínio, metadado `stride_m`). `Tank_Back` mantém o repouso; `Coat_*` e `Cloak_*` pendem por gravidade com o tronco em pé, deitam ao longo do corpo na queda, afastam-se da coxa do lado e são inclinados por bisseção quando tocariam o piso. As reações a dano mantêm os braços do `idle` (arma e escudo não caem). A queda é assada a 60 Hz; os demais clipes a 30 Hz. Os golpes levam marcadores `impact` e `settle`, que amarram o clipe ao impacto autoritativo.

`framing_aabb` foi medido a 60 Hz sobre todos os clipes novos (corpo skinned e props) e ampliado com margem de 2 cm onde uma pose saía da caixa anterior; ele nunca diminui:

| Aliado | Caixa anterior | Caixa atual |
|---|---|---|
| `ally-01-guard` | x -1.07…0.83, y -0.02…2.00, z -0.85…1.06 | x -1.18…0.93, y -0.09…2.00, z -1.05…1.12 |
| `ally-02-gunner` | x -0.46…0.47, y -0.02…1.99, z -1.03…1.05 | x -0.68…1.08, y -0.02…1.99, z -1.18…1.05 |
| `ally-03-alchemist` | x -0.58…0.59, y -0.02…1.98, z -0.90…1.06 | x -1.14…1.13, y -0.02…1.98, z -1.17…1.07 |
