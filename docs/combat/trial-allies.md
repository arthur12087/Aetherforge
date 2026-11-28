# Aliados no ensaio da fornalha

Abra `res://NavigationTrial.tscn` para percorrer a fornalha com Guarda, Pistoleiro e Alquimista. Ao chegar ao pátio final, o grupo enfrenta uma sentinela de teste em postos fixos. `F` ativa o escudo, Espaço pausa, `C` salva um checkpoint volátil, `R` restaura e Tab inicia outra tentativa pelo outro contorno.

```powershell
. ./scripts/Environment.ps1
& $godotExe --path $clientDir res://NavigationTrial.tscn
```

Os slots estáveis 0/1/2 correspondem ao Guarda/tanque, ao Pistoleiro/DPS e ao Alquimista/suporte. Os wrappers do PR #8 (`7fecb6f`) retêm a raiz em escala 1, a frente em −Z e os pontos HeadAnchor, AimPoint e Muzzle. A posição e a direção de movimento são lidas da navegação. O controlador visual usa giro limitado a 720 °/s e avança o ciclo de marcha pela distância percorrida, com 2,33 m por ciclo. O raio de 0,35 m e o clearance de 0,45 m pertencem à navegação.

O relógio inteiro de `TrialEncounter` usa as janelas C2.1 de Guarda, DPS, infusão e sentinela. O início fixa autor, alvo e potência. O impacto aplica HP uma vez, com ordem por slot e verificação de alcance e visão dos postos. A infusão prioriza o vivo com menor proporção de HP dentro do limiar de 72%. O escudo manual tem duração de 4 s, recarga de 12 s e recebe 35% do dano no Guarda. O modo de prova programa a ativação em 2,6 s para medir a mitigação. A variante letal permite examinar morte e continuidade.

O AnimationPlayer é amostrado pelo tempo lógico. O contato do golpe, tiro e pulso mapeia para 0,38 s, 0,20 s e 0,40 s de seus clipes. A transição visual de 85 ms conserva a pose anterior e usa a fase já transcorrida. A prioridade é morte, ação primária, brace, reação ao dano e locomoção. A queda usa diretamente o clipe revisado e mantém a pose final. O traço usa Muzzle e AimPoint e vive por 140 ms a partir do impacto confirmado. O checkpoint guarda relógios, eventos, pose, transição, esqueleto, LOD, câmera e geração da tentativa.

## Câmera e LOD

A câmera ortográfica de 45°/55° enquadra os oito cantos de `metadata/framing_aabb` de cada wrapper, transformados pelo giro, e os quads dos rótulos posicionados em HeadAnchor. O viewport normal mantém o limite de 14 m. Em 640×180, o experimento admite a extensão mínima adicional quando os envelopes conservadores exigem mais de 14 m para preservar a margem de 4 px. A ressalva histórica de 976×180 continua aberta.

A cobertura é a diferença vertical projetada em pixels entre raiz e HeadAnchor. A malha muda para LOD1 abaixo de 80 px e retorna a LOD0 acima de 92 px. Dentro da faixa mantém o nível atual. A troca usa o mesmo esqueleto, player, material e equipamentos do wrapper, com binds de LOD1 mapeados por nome e repouso conferido no carregamento. As sondas alternam 1136×780 e 640×180 durante uma pausa na preparação do Guarda, comparando tempo, pose e âncoras.

## Reproduzir

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Build.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-Integration.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -SkipBuild -SkipChecks -Allies -Screenshots -Interpolated -OutputDirectory artifacts/navigation/ally-N
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -SkipBuild -SkipChecks -Allies -Screenshots -Interpolated -South -Compact -Lethal -OutputDirectory artifacts/navigation/ally-S
```

`-ClipFrames` exporta frames brutos de uma execução gráfica separada para gravar trechos da travessia N e do encontro. As métricas comparativas usam execução sem essa exportação. As checagens de geometria amostram malha skinned, props e folga de vértices abaixo de 0,40 m na altura da mureta. A medição contínua da câmera usa o envelope e os quads.

A fatia demonstra um encontro isolado. Postos móveis, validação de alinhamento para início de ações, ataque básico do suporte, escalonamento completo de pesados e escudo automático, HUD/Stage/Vitals, continuidade da expedição, recuperação geral do corredor e QA humano ficam para a sequência de integração.
