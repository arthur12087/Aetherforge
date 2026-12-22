# Áudio de combate — procedência

Não há arquivos de áudio importados. Todo som da expedição é **síntese original** gerada em tempo de execução por código do próprio projeto:

- `src/Aetherforge.Client/CombatSoundBank.cs`: 45 camadas e 157 variações, feitas com osciladores, ruído filtrado (biquad), parciais modais inarmônicas, FM, saturação `tanh` e uma reverberação Schroeder simples. Cada variação usa uma semente fixa (FNV-1a do nome + índice) e é determinística.
- `src/Aetherforge.Client/CombatCueCatalog.cs`: mapeamento evento → cue (camadas, nível, atraso, bus, prioridade).
- `src/Aetherforge.Client/ExpeditionAudio.cs`: mixagem em tempo real (buses, vozes, ducking).

Não há amostras, gravações, bibliotecas CC0, serviços de geração (ElevenLabs ou outros) nem material de terceiros. O conteúdo é autoral do projeto e não exige licença adicional.

As renderizações em `artifacts/expedition-audio/cues/*.wav` são produzidas por `scripts/Test-ExpeditionAudio.ps1` para escuta e medição. São evidência de verificação, não recursos de runtime, e ficam fora do git como o resto de `artifacts/`.

| Camada | Receita |
|---|---|
| `guard.swing`, `alch.throw`, `enemy.swish`, `foreman.swing` | Ruído em passa-banda com varredura de frequência, envelope crescente até o impacto |
| `guard.hammer`, `impact.armor` | Baque senoidal com queda de pitch + parciais metálicas modais + clique de ruído, saturado |
| `metal.ring`, `shield.block` | Parciais modais longas + reverberação; o bloqueio soma um zap FM |
| `debris`, `slam.tail` | Grãos modais esparsos com densidade decrescente + ronco de ruído grave |
| `gunner.cock`, `gunner.mech` | Dois cliques metálicos modais e deslize de ruído |
| `gunner.bang` | Estalo de ruído branco + corpo em passa-baixa com varredura + baque grave, saturado |
| `gunner.echo` | Rajadas filtradas em reflexões discretas (85–410 ms) + reverberação |
| `gunner.casing` | Quatro quiques metálicos agudos com intervalos decrescentes |
| `alch.uncork`, `alch.shatter`, `alch.fizz` | Estalo de rolha e líquido modulado; vidro com 16 parciais aleatórias; chiado e bolhas |
| `infusion.charge`, `infusion.bloom` | Harmônicos subindo uma oitava com vibrato; acorde de sinos com brilho e reverberação |
| `shield.up` | Zumbido dente-de-serra aditivo subindo + zap FM + trava metálica |
| `impact.flesh`, `impact.metal`, `ally.hurt`, `rat.bite` | Baques e ruído filtrado por material |
| `rat.squeak`, `death.rat` | Chirp senoidal com vibrato, subindo ou descendo |
| `rat.yelp` (GAMELAB-88) | Chirp curto de 60–120 ms, sobe e cai rápido, com 2º e 3º harmônicos e um clique de ruído agudo |
| `foreman.clank` (GAMELAB-88) | Parciais modais de chapa (340–2890 Hz) + quatro chocalhos curtos com cliques, saturados |
| `foreman.grunt` (GAMELAB-88) | Dente-de-serra de 96→74 Hz com aspereza a 31 Hz, filtrado em dois formantes (~190 e ~470 Hz), saturado |
| `impact.sub` (GAMELAB-88) | Baque senoidal de 118→76 Hz (pico medido 78–88 Hz) + 2º harmônico curto para ler em alto-falante de notebook |
| `mech.whir`, `mech.zap`, `death.mech` | Onda quase quadrada com varredura; FM descendente; desligamento com faíscas |
| `foreman.windup`, `foreman.slam`, `death.foreman` | Vapor subindo com drone e apito; estrondo grave com crash metálico; descarga de vapor e colapso |
| `body.fall`, `ally.down` | Dois baques e tilintar de equipamento; baque com dois tons descendentes |
| `step` | Bota em grade: baque curto, areia filtrada e tique metálico (6 variações) |
| `ui.victory`, `ui.complete`, `ui.defeat`, `ui.coins` | Metais aditivos em arpejo; acorde final; sinos descendentes; pings de moedas |
| `amb.boiler` | Zumbido de 50/100/150 Hz com ondulação lenta + ronco filtrado, loop de 4 s sem emenda |
