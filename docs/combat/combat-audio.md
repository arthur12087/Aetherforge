# Áudio de combate da expedição (GAMELAB-86)

Paleta sonora em camadas para a expedição espacial C2, com mixagem por buses, vozes com prioridade e sincronia com o impacto autoritativo. É toda síntese original; a procedência está em `src/Aetherforge.Client/Assets/Audio/PROVENANCE.md`.

## Estrutura

| Arquivo | Papel |
|---|---|
| `CombatSoundBank.cs` | Síntese em C# puro, sem Godot: 45 camadas e 157 variações determinísticas, geradas uma vez por processo em thread de fundo (cerca de 0,5 s) |
| `CombatCueCatalog.cs` | Evento autoritativo → cue: camadas, nível, atraso, bus e prioridade |
| `ExpeditionAudio.cs` | Buses, pool de vozes, camadas atrasadas, ducking, passos, pausa e mute |
| `ExpeditionAudioCheck.cs` e `scripts/Test-ExpeditionAudio.ps1` | Verificação headless e medição |

## Camadas por ação

Cada ação tem três tempos, todos presos a eventos do domínio:

- **Antecipação** em `ActionStarted`: balanço do martelo, engatilhar, rolha, carga da infusão, guincho, servo, giro do Capataz e o vapor do golpe pesado (900 ms até o impacto).
- **Contato** em `ActionReleased` (disparo, arremesso, zap) e `ActionResolved` (impacto). O som do impacto soma o golpe de quem bate com o material do alvo: carne (ratos e catadores), metal (sentinela, drone, vigia), armadura (Capataz) ou aliado.
- **Cauda**: anel metálico, detritos, eco do salão, cápsula, chiado do frasco e ronco do golpe pesado.

Golpes letais acrescentam a morte e a queda do alvo. O bloqueio do escudo só toca quando o alvo é o Guarda e o escudo cobre o instante do impacto: `PreventedAmount` também inclui a armadura e não serve sozinho. Vitória de etapa, rota concluída e derrota tocam no bus de UI.

### A voz do inimigo (GAMELAB-88, fase 3)

- **Rato**: golpe não letal num rato toca `rat.yelp`, um guincho de 60–120 ms. Ele entra 15 ms depois do transiente do golpe, com pitch aleatório de ±2,2 semitons (cerca de ±13,5 %). Catadores mantêm o `rat.squeak` antigo.
- **Capataz**: golpe do martelo do Guarda, ou golpe de 30 de dano ou mais, soma `foreman.clank` (armadura) no contato e `foreman.grunt` (grunhido grave) 25 ms depois. Na morte, o grunhido sai e fica `death.foreman`.
- **Graves**: `impact.sub`, um baque de cerca de 80 Hz, entra no martelo do Guarda, no golpe pesado do Capataz, nos golpes letais em inimigos e nos golpes pesados no Capataz. É uma camada por cue, no nível da razão mais forte.
- **Mesmo quadro**: todos os transientes de contato do golpe (martelo, material, sub, armadura) têm atraso zero. Só vozes e caudas são atrasadas.

A cada disparo, a variação é escolhida sem repetir a anterior, com pitch aleatório de ±0,2 a ±1,2 semitom por camada. A semente vem do evento e da tentativa, então a mesma rota soa igual em toda reprodução.

## Mixagem

- **Buses** `CombatSfx`, `CombatAmbient` e `CombatUi` enviam para `Master`. SFX e UI têm passa-alta em 40 Hz e limitador rígido em −1,5 dBFS.
- **Ganho**: SFX recebe +3 dB e UI +2 dB sobre os níveis do catálogo. O ambiente da caldeira fica em −26 dB.
- **Ducking**: golpe pesado do Capataz, morte do Capataz, a última morte de cada etapa e as vinhetas de resultado baixam o ambiente em 7 dB. O ataque é de cerca de 30 ms, a sustentação de 280 ms e o retorno de cerca de 0,6 s.
- **Ducking de SFX (GAMELAB-88)**: nesses mesmos eventos grandes, as outras vozes de SFX baixam 4,5 dB por 220 ms, com ataque de 10 ms e retorno de 150 ms. As camadas principais do próprio evento (prioridade 4 ou mais) e o bus de UI não baixam.
- **Vozes**: 16 de SFX e 4 de UI. Quando o pool está cheio, a voz de menor prioridade e mais antiga é roubada, desde que a nova tenha prioridade maior ou igual; senão a camada é descartada. Camadas idênticas no mesmo quadro tocam uma vez só.
- **Passos**: cada aliado em movimento dá um passo a cada 460 ms, defasado por aliado. O volume é −24 dB na marcha e −28 dB em combate.

## Sincronia, pausa, restauração e mute

- Os cues saem de `PresentationBatch.Feedback` e, para vitória e resultado, de `Confirmed`. Os dois usam o mesmo filtro de frescor de 250 ms e a mesma regra `ShouldPlay` do coordenador. Assim, nada se repete após pausa, janela oculta, restauração em memória ou reinício.
- A latência entre o evento autoritativo e o envio do cue é de no máximo um quadro: 33,3 ms a 30 FPS.
- Camadas atrasadas usam o relógio do jogo e congelam junto com a pausa. Reinício e restauração limpam a fila.
- **M** liga e desliga o som: silencia os três buses e para as vozes. Nenhum cue carrega informação exclusiva. Números flutuantes, VFX e a manchete da barra ("Capataz prepara golpe pesado", "Guarda protegido", dano e cura) continuam mostrando tudo sem som.

## Medições

Gravações da rota a 1×, 976×180, feitas com o Movie Maker do Godot a 30 FPS fixos. O áudio é capturado direto do mixer, sem tocar nas caixas de som. Integrado e pico são de `ffmpeg ebur128`.

| Gravação | LUFS integrado | Pico | Marcha (S) | Combate (S) | Capataz (S) |
|---|---|---|---|---|---|
| Antes (`8b60b7a`) | −39,6 | −12,6 dBFS | −48 | −36 a −40 | −36 |
| Depois | −22,2 | −2,5 dBFS | −38 | −23 a −27 | −18,5 a −20 |

Tabela de cues, gerada por `Test-ExpeditionAudio.ps1`. Pico e LUFS vêm da renderização offline de cada cue, com o ganho de bus incluído e sem pitch aleatório. O LUFS é o momentâneo máximo (janela de 400 ms, ponderação K da BS.1770, mono tocado nos dois canais). A coluna "Na rota" conta os disparos na rota 1× preparada. A latência é o maior atraso entre o evento autoritativo e o envio do cue.

| Cue | Evento | Bus | Camadas (catálogo, atraso, prioridade) | Pico dBFS | LUFS M máx | Na rota | Latência máx ms |
|---|---|---|---|---|---|---|---|
| `alchemist.hit.armor` | ActionResolved | SFX | alch.shatter −15 dB p3<br>alch.fizz −26 dB p1<br>impact.armor −19 dB p3 | −10,5 | −21,7 | 5 | 30,0 |
| `alchemist.hit.flesh` | ActionResolved | SFX | alch.shatter −15 dB p3<br>alch.fizz −26 dB p1<br>impact.flesh −20 dB p3<br>rat.yelp −20 dB +15 ms p3 | −10,1 | −23,1 | 4 | 33,3 |
| `alchemist.hit.metal` | ActionResolved | SFX | alch.shatter −15 dB p3<br>alch.fizz −26 dB p1<br>impact.metal −20 dB p3 | −11,4 | −23,7 | 8 | 33,3 |
| `alchemist.kill.metal` | ActionResolved | SFX | alch.shatter −15 dB p3<br>alch.fizz −26 dB p1<br>impact.metal −20 dB p3<br>death.mech −19 dB +20 ms p4<br>body.fall −24 dB +160 ms p2<br>impact.sub −15 dB p3 | −7,8 | −20,7 | 1 | 16,7 |
| `alchemist.ready` | ActionStarted | SFX | alch.uncork −24 dB p1 | −25,0 | −42,8 | 20 | 33,3 |
| `alchemist.throw` | ActionReleased | SFX | alch.throw −19 dB p2 | −20,0 | −33,4 | 18 | 33,3 |
| `drone.hit.ally` | ActionResolved | SFX | impact.metal −20 dB p2<br>ally.hurt −19 dB p3 | −13,3 | −29,6 | 12 | 33,3 |
| `drone.shielded.ally` | ActionResolved | SFX | impact.metal −20 dB p2<br>ally.hurt −19 dB p3<br>shield.block −14 dB p5 | −9,6 | −22,9 | 2 | 33,3 |
| `foreman.heavy-windup` | ActionStarted | SFX | foreman.windup −15 dB p5 | −14,0 | −22,0 | 1 | 33,3 |
| `foreman.hit.ally` | ActionResolved | SFX | impact.armor −16 dB p3<br>debris −28 dB p0<br>ally.hurt −19 dB p3 | −11,0 | −21,9 | 2 | 20,0 |
| `foreman.shielded.ally` | ActionResolved | SFX | impact.armor −16 dB p3<br>debris −28 dB p0<br>ally.hurt −19 dB p3<br>shield.block −14 dB p5 | −7,4 | −19,7 | 1 | 20,0 |
| `foreman.windup` | ActionStarted | SFX | foreman.swing −21 dB p2 | −21,0 | −34,1 | 3 | 33,3 |
| `foremanheavy.shielded.ally` | ActionResolved | SFX | foreman.slam −9 dB p6<br>slam.tail −21 dB p2<br>ally.hurt −19 dB p3<br>shield.block −14 dB p5<br>impact.sub −11 dB p3 | −0,9 | −13,0 | 1 | 33,3 |
| `guard.hit.armor` | ActionResolved | SFX | guard.hammer −13 dB p4<br>metal.ring −29 dB p0<br>debris −30 dB p0<br>impact.armor −19 dB p3<br>foreman.clank −17 dB p4<br>foreman.grunt −15 dB +25 ms p4<br>impact.sub −14 dB p3 | −3,5 | −17,3 | 6 | 26,7 |
| `guard.hit.flesh` | ActionResolved | SFX | guard.hammer −13 dB p4<br>metal.ring −29 dB p0<br>debris −30 dB p0<br>impact.flesh −20 dB p3<br>rat.yelp −20 dB +15 ms p3<br>impact.sub −16 dB p3 | −5,6 | −19,8 | 9 | 26,7 |
| `guard.hit.metal` | ActionResolved | SFX | guard.hammer −13 dB p4<br>metal.ring −29 dB p0<br>debris −30 dB p0<br>impact.metal −20 dB p3<br>impact.sub −16 dB p3 | −6,4 | −20,5 | 8 | 10,0 |
| `guard.windup` | ActionStarted | SFX | guard.swing −22 dB p1 | −22,0 | −35,2 | 27 | 33,3 |
| `gunner.hit.armor` | ActionResolved | SFX | impact.armor −15 dB p3<br>foreman.clank −17 dB p4<br>foreman.grunt −15 dB +25 ms p4<br>impact.sub −14 dB p3 | −5,0 | −17,6 | 8 | 26,7 |
| `gunner.hit.flesh` | ActionResolved | SFX | impact.flesh −15 dB p3<br>rat.yelp −20 dB +15 ms p3 | −14,0 | −27,5 | 7 | 30,0 |
| `gunner.hit.metal` | ActionResolved | SFX | impact.metal −15 dB p3 | −14,0 | −28,1 | 8 | 30,0 |
| `gunner.kill.armor` | ActionResolved | SFX | impact.armor −15 dB p3<br>death.foreman −11 dB +40 ms p6<br>impact.sub −15 dB p3 | −5,6 | −15,9 | 1 | 10,0 |
| `gunner.kill.flesh` | ActionResolved | SFX | impact.flesh −15 dB p3<br>death.rat −21 dB +30 ms p4<br>body.fall −20 dB +140 ms p3<br>impact.sub −15 dB p3 | −7,9 | −19,4 | 5 | 30,0 |
| `gunner.kill.metal` | ActionResolved | SFX | impact.metal −15 dB p3<br>death.mech −19 dB +20 ms p4<br>body.fall −24 dB +160 ms p2<br>impact.sub −15 dB p3 | −7,7 | −22,3 | 3 | 30,0 |
| `gunner.ready` | ActionStarted | SFX | gunner.cock −25 dB p1 | −26,0 | −44,1 | 36 | 33,3 |
| `gunner.shot` | ActionReleased | SFX | gunner.bang −13 dB p4<br>gunner.echo −25 dB p1<br>gunner.mech −23 dB +70 ms p2<br>gunner.casing −28 dB +230 ms p1 | −10,6 | −23,4 | 35 | 30,0 |
| `march.step` | fora da rota | SFX | step −24 dB p0 | −24,0 | −42,5 | — | — |
| `mech.shot` | ActionReleased | SFX | mech.zap −21 dB p2 | −21,0 | −29,2 | 17 | 33,3 |
| `mech.windup` | ActionStarted | SFX | mech.whir −27 dB p1 | −29,0 | −33,7 | 19 | 26,7 |
| `rat.hit.ally` | ActionResolved | SFX | rat.bite −17 dB p3<br>ally.hurt −19 dB p3 | −12,9 | −30,4 | 6 | 26,7 |
| `rat.kill.ally` | fora da rota | SFX | rat.bite −17 dB p3<br>ally.hurt −19 dB p3<br>ally.down −16 dB +60 ms p5 | −12,9 | −26,1 | — | — |
| `rat.windup` | ActionStarted | SFX | rat.squeak −27 dB p1 | −29,0 | −33,7 | 6 | 33,3 |
| `rest.heal` | heal | SFX | infusion.bloom −19 dB p3 | −19,0 | −29,1 | 6 | 30,0 |
| `route.complete` | StageWon | UI | ui.complete −15 dB p5<br>ui.coins −21 dB +650 ms p3 | −15,4 | −23,0 | 1 | 0,0 |
| `route.defeat` | fora da rota | UI | ui.defeat −17 dB p5 | −19,0 | −26,6 | — | — |
| `scavenger.hit.ally` | ActionResolved | SFX | rat.bite −17 dB p3<br>ally.hurt −19 dB p3 | −12,9 | −30,4 | 2 | 26,7 |
| `scavenger.windup` | ActionStarted | SFX | enemy.swish −24 dB p1 | −25,0 | −39,0 | 6 | 33,3 |
| `sentry.hit.ally` | ActionResolved | SFX | impact.metal −20 dB p2<br>ally.hurt −19 dB p3 | −13,3 | −29,6 | 2 | 10,0 |
| `shield.raise` | ShieldActivated | SFX | shield.up −16 dB p4 | −16,0 | −26,9 | 1 | 33,3 |
| `stage.victory` | StageWon | UI | ui.victory −16 dB p5<br>ui.coins −21 dB +420 ms p3 | −17,0 | −23,5 | 4 | 30,0 |
| `watcher.hit.ally` | ActionResolved | SFX | impact.metal −20 dB p2<br>ally.hurt −19 dB p3 | −13,3 | −29,6 | 3 | 10,0 |
| `ambient.boiler (loop)` | loop | Ambient | amb.boiler −26 dB, ducking −7 dB | −32,0 | −38,9 | — | — |
A rota preparada teve 304 cues de 37 tipos, com latência média de 21,0 ms, p95 de 33,3 ms e máximo de 33,3 ms. As linhas "fora da rota" são renderizadas pelo verificador porque a rota preparada não as alcança.

## Verificação

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-ExpeditionAudio.ps1
```

O verificador confere:

- **Paleta**: amostras finitas, sem clipping, determinísticas, variações distintas e loop sem emenda.
- **Rota completa a 1×**: cinco vitórias, cada uma soando uma vez.
- **Pausa**: 1,2 s pausado sem nenhum cue.
- **Restauração**: os cues já ouvidos não se repetem ao re-simular.
- **Janela oculta**: 1 s sem cue e nada velho ao voltar.
- **Reinício**: só cues da nova tentativa.
- **Latência**: no máximo um quadro.
- **Voz do inimigo (GAMELAB-88)**: guincho do rato de 60–120 ms, até 30 ms depois do transiente e com pitch de 10–15 %; armadura, grunhido e sub nos golpes pesados no Capataz; sub perto de 80 Hz (pico medido por DFT); transientes de contato no mesmo quadro; última morte de cada etapa com ducking; ducking de SFX de 3–6 dB por 150–300 ms.

`audio.json` e `cues/*.wav` ficam em `artifacts/expedition-audio/`. O check de apresentação espacial continua recebendo as mesmas famílias de antes (`rifle`, `metal`, `shield`, `heal`, `steam`) pelos mesmos eventos.

## Limites

- A latência de saída do driver (WASAPI) soma-se ao quadro e não foi medida aqui: o Movie Maker usa o driver Dummy.
- A escuta e a avaliação de "caprichado" ainda precisam do ouvido do Arthur na janela real.
- O modo clássico (não espacial) usa a mesma paleta pelos eventos antigos (`heal`, `shield`, `attack`, `kill`). Sem passos por aliado.
