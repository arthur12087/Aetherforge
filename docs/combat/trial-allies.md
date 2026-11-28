# Aliados no ensaio da fornalha

Abra `res://NavigationTrial.tscn` para percorrer a fornalha com Guarda, Pistoleiro e Alquimista. Ao chegar ao pátio final, os aliados saem da marcha e escolhem postos para enfrentar a sentinela. `F` ativa o escudo, Espaço pausa, `C` salva um checkpoint volátil, `R` restaura e Tab inicia outra tentativa pelo outro contorno.

```powershell
. ./scripts/Environment.ps1
& $godotExe --path $clientDir res://NavigationTrial.tscn
```

Os slots estáveis 0/1/2 correspondem ao Guarda/tanque, ao Pistoleiro/DPS e ao Alquimista/suporte. Os wrappers do PR #8 (`7fecb6f`) retêm a raiz em escala 1, a frente em −Z e os pontos HeadAnchor, AimPoint e Muzzle. A animação de marcha avança pela distância percorrida, com 2,33 m por ciclo. O raio de 0,35 m e o clearance de 0,45 m pertencem à navegação.

A reserva de postos segue Guarda, Pistoleiro e Alquimista. Anéis C1 em passos de 30° geram candidatos, filtrados por clearance, ocupação, coesão, alcance e visão. O suporte prioriza cobertura dos vivos e do Guarda e o lado protegido. O custo do caminho e a ordem dos anéis e ângulos resolvem os demais empates. Uma reta certificada que atinge o limite inferior dispensa a expansão. As demais buscas compartilham 512 expansões por rodada de 100 ms no ensaio, com teto de 8.192. Dois segundos em `PathPending` sinalizam `NavigationBudgetExceeded`. A reserva dura pelo menos 0,60 s diante de deslocamento do mesmo alvo. A partir de 0,50 m pede-se outro posto após o compromisso, salvo invalidação da geometria, troca de foco ou bloqueio físico.

Após `NoPath`, mudanças de posição, ocupação ou reserva permitem reavaliar o posto na próxima rodada, dentro do mesmo orçamento. A primeira reserva de um papel aguarda a janela inicial de recuperação do papel anterior. Após 1 s sem posto ocorre uma busca de recuperação, mesmo com geometria estável. Com `NoPath` persistente por 8 s, o ensaio entra em `NavigationBlocked` e registra o ator e o objetivo. Enter pede nova busca. Se a falta de posto persistir após o pedido, o Hold volta em 1 s. Pausa e restore preservam os prazos e as buscas.

No pátio, `TrialEncounter` confirma posição e rumo em miligraus. O giro toma o arco curto, resolve 180° no sentido positivo e usa até 360°/s em movimento ou 540°/s durante uma ação. A ação começa com posto, alcance e visão válidos e erro ≤15°. A raiz fica plantada durante preparação e recuperação. Cada ação fixa o alvo e revalida alcance e visão no impacto, com um único registro de resolução e delta zero se a geometria falhar.

O ensaio usa as janelas C2.1 de Guarda, Pistoleiro, Alquimista e sentinela, mais o pesado anunciado no pátio final. Empates de impacto são processados nessa ordem. Cada ação mantém os mesmos IDs de geração, autor e alvo até o único resultado de resolução ou cancelamento. Morte invalida imediatamente ações pendentes do morto ou apontadas para ele. Um sobrevivente com ação cancelada conserva recuperação e cadência.

O pesado anunciado prepara por 0,90 s, recupera até 1,40 s, fica elegível inicialmente em 6 s e reagenda o próximo vencimento para `início + 12 s` sem acumular cópias por atraso, substituindo o próximo básico elegível. O escudo do Guarda opera em intervalo semi-aberto `[ActivatedAt, ExpiresAt)` de 4 s com recarga de 12 s e mitigação pós-defesa de 0,35 sem reaplicar piso 1. Comandos manuais (`F` ou `OperationId`) e decisões automáticas compartilham o mesmo núcleo de validação e mutação: no mesmo instante, o manual entra primeiro e o automático observa cobertura/recarga sem reativar, enquanto retries devolvem `Replay` sem nova recarga. O escudo automático aciona em `ImpactAt - 0,60 s` contra pesado mirando o Guarda, reserva o uso quando há pesado previsto até `agora + 12,60 s`, e só quebra a reserva em emergência (`HP <= 35%` ou letal anunciado em `0,60 s`) se o dano letal chegar antes de cura já iniciada ou se continuar letal após a cura prevista no mesmo microssegundo. O HUD expõe reserva, recarga e risco de pesado descoberto. A variante letal permite examinar emergência, risco e morte.

O Alquimista compartilha um slot entre básico (2,4 s entre inícios) e infusão (4 s de recarga própria). O básico libera e resolve em +200 ms, recupera até +440 ms e usa visão e alcance de 4,50 m. Seu ataque inicial de 6 menos a armadura 4 da sentinela aplica 2 HP. A infusão resolve em +360 ms, recupera até +600 ms e usa visão e alcance de 6 m. Com infusão disponível, vence o vivo em até 72% do máximo com menor razão HP/máximo, com desempate Guarda, Pistoleiro e Alquimista. Se o posto de cura continuar inacessível após 1 s, tenta o próximo ferido elegível. Um posto atual já válido permite curar sem deslocamento. Uma ação comprometida mantém seu alvo e sua recuperação.

O AnimationPlayer é amostrado pelo tempo lógico. O contato do golpe, tiro e pulso mapeia para 0,38 s, 0,20 s e 0,40 s de seus clipes. A transição visual de 85 ms conserva a pose anterior e usa a fase já transcorrida. A prioridade é morte, ação primária, brace, reação ao dano e locomoção. A queda usa diretamente o clipe revisado e mantém a pose final.

No ensaio, o básico do Alquimista reaproveita o gesto do wrapper de infusão com a janela do tiro, o rótulo de ataque e o feedback de dano.

No fim do prazo de busca de cura, o ensaio revalida o paciente e a âncora atual. Se a pose estacionária já tiver alcance e visão, reserva a própria âncora e mantém o paciente, inclusive com a busca anterior pendente.

Cada avanço devolve os resultados confirmados em sequência. A cena aplica o HP do lote e mantém um cursor por geração. Traços e números usam as posições certificadas no timestamp do impacto, com a altura do contato do ensaio. Os traços duram 250 ms e os números, 650 ms. Resultados recebidos com mais de 250 ms de idade entram no resumo, preservando HP. Erros espaciais podem mostrar o motivo, com delta zero. O checkpoint guarda o cursor, o HP apresentado e os efeitos ativos junto com relógios, eventos, esqueleto, LOD, câmera e geração. A tecla Tab abre uma geração nova.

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
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -SkipBuild -SkipChecks -Allies -ImpactRegression -Screenshots -Interpolated -OutputDirectory artifacts/navigation/impact-regression
```

`-ClipFrames` exporta frames brutos de uma execução gráfica separada para gravar trechos da travessia N e do encontro. As métricas comparativas usam execução sem essa exportação. As checagens de geometria amostram malha skinned, props e folga de vértices abaixo de 0,40 m na altura da mureta. A medição contínua da câmera usa o envelope e os quads.

A fixture `-ImpactRegression` usa a agenda aceita em `91ac391` com a sentinela normal, a infusão como ação do Alquimista e escudo aos 2,6 s. O avanço de 40.001 µs cruza 3.800.000 e 3.840.000 µs e deve mostrar Guarda 100→86 e sentinela 118→96 HP. O rodapé é remontado a cada amostra, com uma entrada por resultado ativo. Os demais smokes usam o básico e a prioridade de cura atuais.

A fatia demonstra o encontro e o lote de impactos isolados. A agenda C2 restante, HUD/Stage/Vitals, continuidade da expedição e QA humano ficam para a sequência de integração.
