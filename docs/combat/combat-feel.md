# Feeling do combate da expedição (GAMELAB-64 e GAMELAB-88)

Camada só de apresentação sobre a expedição espacial C2. Dano, HP, cadência e eventos vêm do domínio. Nada aqui lê ou escreve a simulação. O verificador de apresentação compara os 449 eventos da rota com uma rodada pura do domínio: ids, tipos, tempos e HP antes e depois são iguais.

O plano completo, com fontes, é o anexo `Plano-Feeling-Combate-Aetherforge.md` da GAMELAB-64. Os valores abaixo são os do código, prontos para calibrar no jogo.

## Onde está

| Arquivo | Papel |
|---|---|
| `src/Aetherforge.Client/ExpeditionImpactFeel.cs` | Hit-stop, reação do corpo, flash, morte, câmera lenta, trauma e orçamento |
| `src/Aetherforge.Client/ExpeditionStage.Spatial.cs` | Aplica tudo no palco: relógio do palco, ordem por quadro e enquadramento |
| `src/Aetherforge.Client/ExpeditionVitals.cs` | Números: níveis, soma de golpes e encaixe |
| `src/Aetherforge.Client/ExpeditionAudio.cs`, `CombatCueCatalog.cs`, `CombatSoundBank.cs` | Voz do inimigo, graves, ducking e orçamento de som (ver `combat-audio.md`) |
| `ExpeditionSpatialPresentationCheck.*.cs`, `ExpeditionAudioCheck.Voices.cs` | Verificações |

## Fase 1: o corpo reage (GAMELAB-64)

Hit-stop em todo golpe (`15 ms + 120 ms × dano/HP`, teto de 130 ms), tremor da vítima, recuo, inclinação, squash com volume constante e flash branco por instância.

## Fase 2: a morte como recompensa

| Morte | Movimento |
|---|---|
| Martelo (Guarda) | Lançamento balístico para trás e para cima. Pico de 0,9 corpo no rato (0,32 no Capataz) a 340 ms do fim do hit-stop, o que dá cerca de 470 ms após o golpe. Giro de 180° (rato, sentinela), 270° (humanoides, Capataz) ou 360° (drone). Quique de 16 % da altura em 220 ms, com squash |
| Tiro (Pistoleira) | Tombo de 90° em 300 ms, com queda quadrática e rebote de cerca de 9°. O rato rola de lado |
| Poção (Alquimista) | Derrete numa poça verde em 650 ms, com brilho jade e partículas subindo |

- O corpo fica no chão até 1,6 s após o golpe e some até 1,9 s, com uma nuvem de poeira. O encontro retira os atores 2 s após a última morte, então nada some de repente.
- **Câmera lenta** só na última morte de cada etapa e na morte do Capataz: 2 quadros parados (33 ms), 0,3× por 320 ms e um retorno suave de 300 ms, com pico de 2,5×. É o relógio do palco que atrasa. Simulação, números e som seguem o tempo real, e o palco sempre volta ao relógio da simulação (atraso máximo medido: 267 ms).
- No resultado final, o palco continua no relógio de continuação por até 2,2 s. Assim a última morte termina em vez de congelar no ar depois da cauda de 0,7 s.
- O HP autoritativo manda: inimigo vivo nunca fica com animação de morte. Inimigo morto sem golpe letal visível (restauração ou histórico resumido) já aparece sumido.
- O enquadramento reserva o arco inteiro do lançamento.

## Fase 3: a voz do inimigo

Guincho do rato, armadura e grunhido do Capataz, graves de cerca de 80 Hz e ducking de SFX. Detalhes e medições em `combat-audio.md`.

## Fase 4: câmera, números e orçamento

- **Tremor por trauma** (Eiserloh): tremor = trauma² sobre ruído suave a 18 Hz, só translação e sem rotação. O trauma cai 1,6 por segundo.
  - Somas: golpe pesado do Capataz +0,5, morte do Capataz +0,5, última morte da etapa +0,3 e martelo pesado ou letal +0,25.
  - Teto de 4 px na barra (12 px × trauma²) e de 7 px na janela. O golpe pesado dá 3 px na barra.
  - O HUD é posicionado antes do tremor, com a câmera parada.
  - Para desligar: `--screen-shake=off` ou `--reduce-motion`.
- **Números em três níveis**:
  - Normal: 18 px.
  - Pesado, com 25 % ou mais do HP máximo ou golpe pesado do Capataz: 1,5×, com pop maior.
  - Morte ou chefe: 1,5× em dourado, com uma cruz marcando o golpe letal.
  - Se o número grande não cabe, cai para 1,25× e depois para 1×. A legibilidade vem antes.
- **Soma**: golpes no mesmo alvo até 200 ms depois do anterior se somam num número que cresce e pulsa de novo. A vida do número conta a partir do último golpe.
- **Orçamento por quadro**, contado por quadro de 60 Hz no tempo do evento, para a restauração dar o mesmo resultado que o jogo ao vivo:
  - no máximo 2 hit-stops (golpe pesado do Capataz, depois mortes, depois o hit-stop mais longo);
  - 1 tremor (o maior evento);
  - 3 sons de impacto (mortes e golpe pesado, depois o martelo, depois o maior dano).
  - O de menor prioridade sai.

## Verificação

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-SpatialExpeditionPresentation.ps1 -StageSize 976x180
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-SpatialExpeditionPresentation.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-ExpeditionAudio.ps1
```

`presentation.json` traz os blocos `death`, `budget` e `routeIdentity` com os números medidos.

## Limites

- Os inimigos continuam sendo primitivas sem esqueleto. A morte move o corpo inteiro, não membros. Modelos e animações próprias são a fase 6, que aguarda decisão.
- A barra de postura do Capataz (fase 5) não foi implementada: é regra nova de jogo.
- Os valores são iniciais e precisam do olho do Arthur na janela real.
