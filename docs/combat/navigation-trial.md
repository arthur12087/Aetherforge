## Ensaio isolado C3-A — GAMELAB-64

Cena explícita `src/Aetherforge.Client/NavigationTrial.tscn`, sobre
`e54971d616eac6900a218a4051f8dad4921daea8` (PR #6 aberto). O PR do ensaio deve
ter como base `agent/gameplay-engineer/c8761626ec35`; não main. O corretivo F1–F6
altera o ensaio e inclui seus checks/smoke nos scripts e CI existentes. `project.godot`, Main, Stage, Vitals, áudio,
equipamento, persistência e evidências anteriores permanecem intactos.

Após `scripts/Setup.ps1 -SkipAssets` e `scripts/Build.ps1`, na raiz:

```powershell
$env:DOTNET_ROOT = (Resolve-Path .tools/dotnet).Path
$godot = (Get-ChildItem .tools/godot -Recurse -Filter '*_console.exe' | Select-Object -First 1).FullName
& $godot --path src/Aetherforge.Client res://NavigationTrial.tscn
# Acrescentar -- --north ou -- --south para forçar uma testemunha.
```

Espaço pausa; C cria checkpoint volátil; R restaura; Tab reinicia o ensaio no
outro contorno. Esses controles pertencem somente à janela da cena de ensaio.
Não há dano, inimigos de produção, recompensa, save ou troca da entrada normal.

### Seleção macro em J0

A cena começa em modo automático. Em J0 o grupo aguarda enquanto o A* do ensaio
valida os trechos ordenados até R3 para Guarda, DPS e Suporte. Cada trecho usa
os conectores, a restrição de ramo e os discos dos destinos prioritários que a
marcha usa. O custo de referência é 25,6 m para N e 28 m para S, com desempate
para N. Os custos A* registrados por ator medem os trechos aprovados.

O grupo publica um único compromisso e segue nesse ramo até R3. Uma prova de
`NoPath` no ramo preferido abre a avaliação do seguinte. Duas provas de
`NoPath` deixam o grupo em `NavigationBlocked`, com ramo, trecho, ator e tempo
no diagnóstico. Buscas ainda pendentes compartilham 512 expansões por rodada
de 100 ms. O timeout de 2 s da busca ativa gera `NavigationBudgetExceeded` e
preserva a fronteira para retomada explícita. Durante a seleção, o grupo fica
em J0 sem rotas de entrada nem reservas.

As chaves dos três pedidos vinculam todas as pernas, os custos e os diagnósticos
de `NoPath` à mesma decisão. Uma mudança de chave reinicia a verificação no
ramo preferido, a partir da primeira perna. O restore rejeita checkpoints da
decisão em aberto com chaves divergentes. Um Hold de ambos os ramos só permite
retomada explícita se os pedidos tiverem mudado.

`tests/Aetherforge.NavigationChecks/MacroChecks.cs` reproduz escolha padrão,
empate, N fechado, os dois fechados, timeout com S viável e invalidação de uma
busca. A fixture de fechamento retira os nós do corredor do grafo de roteamento.
`checks.json` registra a sequência, custos, causa, posições e reservas até R3
ou Hold. O teste compara partições de Advance após restaurar checkpoints
antes, durante e após a escolha. Use `scripts/Test-NavigationTrial.ps1` para o
smoke automático e acrescente `-North` ou `-South` para as testemunhas
explícitas. R71-1 permanece a ressalva de resíduo terminal descrita no relatório
de câmera e no parecer GAMELAB-71.

### Incremento visual após 52267cb — referência elevada aprovada

A câmera do ensaio usa projeção **ortográfica**, orientação fixa de **45° em
planta e 55° de inclinação**. A direção vem do vídeo aprovado
`Aetherforge-Gameplay-Ortografico-Kling4-v3.mp4` (anexo Multica
`01a1a3ec-cc0c-7c6c-a8ce-cba7ff8c9193`, SHA256
`7cb84f02fb52f4ad9303a44bc4339f8746e6c03e9d1cafd56f4e2983f8b9b2ce`).
O vídeo orienta composição/leitura; seus ataques, números e animações não são
regras ou evidências do jogo. Não houve nova geração paga ou assets finais.

O enquadramento usa os eixos projetados da câmera e a pose já apresentada,
incluindo orientação da arma. Oito cantos do AABB local de cada mesh contêm o
corpo/arma completos; os quads gerados de Label3D reservam os indicadores. Uma
checagem separada projeta os **vértices reais dos triângulos** e os quads, sem usar
o predicado de fit da câmera como oráculo. A margem absoluta é 4 px; a margem
preferida no chão é 1,5 m. O maior eixo do AABB do frustum no chão continua em
8–14 m, calculado com a rotação diagonal. Se não couber, registrar falha e indicar
o objetivo externo; não mover atores ou ampliar silenciosamente o teto.

Zona de tolerância de 0,75 m e suavização exponencial 6/s mantêm acompanhamento
estável; zoom usa 4/s, com correção imediata somente para proteger a geometria.
Pausa conserva pose/foco; resize refaz o fit e restore/Tab reinicializam a câmera
no estado apresentado. Sem alternar lado da vista nas curvas. O piso mantém a
união C1; juntas de chapa, tons de ferro/fuligem e acabamentos de latão são apenas
composição visual. Carcaças baixas/translúcidas conservam a leitura da máquina
e dos portais. Nenhuma colisão, raio, destino, prioridade ou regra foi alterada.

Comparação dirigida e vídeo **real de runtime em velocidade natural 1×**:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-TrialCamera.ps1 -Before -OutputDirectory artifacts/camera/before-north
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-TrialCamera.ps1 -OutputDirectory artifacts/camera/after-north
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-TrialCamera.ps1 -Natural -Video -OutputDirectory artifacts/camera/natural-north
```

Acrescentar `-South`/`-Compact` para repetir S/640×180. `-Before` extrai exatamente
os dois arquivos de apresentação de 52267cb, compila com o mesmo check e restaura
os bytes atuais em finally; não altera commits/branch. A comparação fixa usa o
mesmo Advance/pose/viewport N/S. `-Natural` usa tempo monotônico real, com pausa
de controle explicitada no JSON. O MP4 é capturado do framebuffer e reamostrado
pelo relógio de parede a 20 FPS, sem aceleração, áudio ou quadros gerados por IA.
Os resizes pausados são mostrados com letterbox no vídeo de tamanho fixo.
É necessário ffmpeg no PATH somente para `-Video`.

O viewport curto **640×180 permanece experimental**. `-Wide -Compact` executa
o diagnóstico explícito em 976×180 e conserva as falhas, sem trocar sua dimensão
por 640. A falha histórica de 976×180 continua registrada. Quads completos não
certificam pixels de glifos, efeitos futuros, percepção humana ou DPI físico;
tempos sintéticos não certificam FPS natural. Resultados desta rodada estão em
`navigation-trial-camera.md` e no pacote anexado à GAMELAB-64.

Para a futura fatia de combate, o adaptador de apresentação deverá oferecer os
bounds da pose, arma, preparação/recuperação e reservas máximas de indicador
antes do fit, com ameaça/objetivo opcionais quando couberem. A sequência continua
**preparação → contato/chegada → HP/número/som/VFX → recuperação**, guiada pela
resolução autoritativa. A câmera apenas enquadra essa apresentação; não dispara
ou corrige impactos/HP. Stage/Vitals/HUD, combate e C3-B/C4/C5 continuam sujeitos
aos gates próprios. A revisão71 no candidato52267cb não certifica este delta visual.

Verificação reproduzível (o runner encerra e propaga falha):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -Screenshots -OutputDirectory artifacts/navigation/north-normal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -Screenshots -Compact -SkipChecks -OutputDirectory artifacts/navigation/north-compact
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -Screenshots -South -SkipChecks -OutputDirectory artifacts/navigation/south-normal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -Screenshots -South -Compact -SkipChecks -OutputDirectory artifacts/navigation/south-compact
```

Sem `-Screenshots`, executa o mesmo runner headless, sem prova gráfica.
O check separado `tests/Aetherforge.NavigationChecks` mede geometria, cápsulas,
busca, clone/restore e fronteiras reais; não invoca o BFS documental de C1.
Desde o corretivo, `Build.ps1` compila o projeto e `Test.ps1` executa a suíte,
smokes headless N/S e exige marcadores/JSONs. O CI guarda `artifacts/navigation/**`
inclusive em falha. JSON `passed=false` e exit não zero são evidência de falha.
`-Interpolated` usa o mesmo `PresentationPosition` interativo com passos sintéticos
de 16.667 µs. Para quatro capturas gráficas, acrescentar essa opção aos comandos
acima. A cena mede vértices reais dos meshes e quads de Label3D com margem de 4 px,
incluindo yaw, pausa/resize, Tab/reset e restore; não mede pixels de glifos/leitura.

Hold descarta o saldo do Advance que cruza a barreira. Ocupação, proximidade
da entrada e espera determinam a ordem de admissão em ambos os sentidos.
O token é confirmado junto com o primeiro microssegundo de movimento aceito.
Pedidos antigos são cancelados antes da expansão/publicação, com nova busca quando
necessária. Restore valida uma cópia completa antes de publicá-la. A ida/volta explícita
dos checks é uma fixture, sem solver de recuperação geral automático.
Matriz, evidências e limites atuais: `navigation-trial-corrective.md`.

### Implementação e provas

`NavigationTrial/TrialGeometry.cs` extrai as bordas externas da união dos sete
retângulos C1. A máscara conserva portais e igualdade de clearance. Arestas
inteiras, produtos largos e cápsulas bloqueiam travessia entre endpoints válidos.
`TrialSearch.cs` usa grade 620×280/origem 0,05 m, oito vizinhos e desempates
f/h/NodeId, conectores verificados, sem alisamento. Reservas de destino por
prioridade impedem que uma chegada obstrua a rota de outro integrante.

`TrialMotion.cs` mantém posições racionais, tempo de segmento, heading lógico,
pedidos, heap/parents/closed, cursor de orçamento, índices e tokens de travessia.
O relógio aceita microssegundos inteiros e conserva as cadências ancoradas
de 50 ms para intenções e 100 ms para busca. A trajetória mantém a velocidade
analítica até o waypoint e fica imóvel até a próxima abertura inteira. A cena
apresenta a pose já confirmada no instante atual. `AppliedPosition` permite
amostrar os subtrechos certificados da janela corrente. A pausa descarta o
tempo de parede.

A admissão em N mantém ordem/direção e distância longitudinal mínima de 0,90 m;
o predicado de discos é contínuo e conserva o mínimo geral de 0,80 m. O último
ocupante libera o sentido no primeiro microssegundo em que alcançar o limiar
de saída, ou quando morrer ou for retirado. A fila pendente continua e o
primeiro avanço confirmado do próximo ingresso publica seu token.
Coesão usa testemunhas de caminho da grade e limites superiores conservadores
transportados por comprimento percorrido; nunca distância euclidiana através
de um sólido. Recertifica perto de 7 m, antes do teto de 8 m. Uma fixture atrasa
o suporte, exige espera do líder e verifica retomada sem Hold espúrio.

O leash é demonstrado separadamente: consulta limitada à área erodida, custo
navegável igual/acima de 6 m e movimento conservador que retorna pelo caminho
ao spawn. Os dois observadores ficam imóveis nessa fixture; ela não certifica
perseguição, seleção de alvo, reset de encontro ou HP de inimigo.

Bloqueio controlado inicia replanejamento após 1 s, retração pelo segmento válido
após 2 s (sem inversão de N), reunião por caminho no último R seguro após 5 s,
e Hold técnico após 8 s ativos. Pending e esperas legítimas não contam como stuck.
Retomar faz uma nova tentativa explícita. A fixture usa uma porta de falha do
piloto, não acrescenta um prop à geometria normativa. Não afirma recuperação
universal de qualquer composição de corpos.

Os checks exercitam ambos os contornos até R5, obstáculos, independência de
destinos, ausência de teleporte, separação, coesão, leash, orçamento/Pending,
timeout, checkpoint durante N, suffix idêntico com partições distintas de tempo,
checkpoint destacado e rejeição de geração divergente. O runner gráfico captura
também pausa/restore e fixtures identificadas de bloqueio, Hold e leash.

### FirstContact temporal no ensaio

`TrialFirstContact.cs` calcula o primeiro contato de discos e bordas. Usa
racionais e raízes quadráticas em tempo absoluto, preserva empates e relata
o primeiro inteiro inválido quando existir na primeira violação contínua.
`TrialMotionPlanning.cs` avança as intenções simultâneas até o último inteiro
do prefixo seguro. A célula de conflito escolhe o conjunto seguro em ordem
de prioridade e publica a espera ao concluir a célula. A retomada parte da
posição aplicada. O checkpoint conserva o trecho, a espera e as filas.

`FirstContactChecks.cs` registra no campo `firstContact` de `checks.json` a
consulta FC-04 do contrato e uma travessia submicrossegundo equivalente com
rotas do ensaio. Inclui partições irregulares, restauração antes e depois
da célula, pausa, retomada e amostragem do ponto intermediário. As sondas
de N exercitam os dois sentidos, saída e morte no mesmo instante, ocupante
remanescente e folga impedida pelo ator que acabou de sair.

### N04 · recuperação e retorno pedido em N

Com aliados admitidos, **T** envia o pedido de retorno pelos tokens vigentes.
O domínio aceita os pedidos pelo ID do aliado e combina os pedidos da mesma
travessia. O grupo termina no sentido concedido e reúne nos postos em torno de
N3 (leste) ou N0 (oeste). Só então a arbitragem normal pode conceder o primeiro
token no sentido oposto. A mesma regra de admissão e os testes de contato
continuam ativos na volta. Ao terminar o retorno, **Tab** inicia outra jornada.
Em pedidos tardios, aliados já fora do corredor podem alinhar primeiro o X
do posto e então chegar à fila de reunião por colunas distintas, quando os
dois trechos são certificados.

A recuperação registra replanejamento em 1 s, alternativa em 2 s, reunião ou
adiamento da reunião em 5 s e Hold em 8 s de bloqueio contabilizado. A alternativa
local verifica pernas laterais certificadas, com até 1,5 m de comprimento adicional
e sem mudar o destino. Ela parte de um centro que coincide exatamente com um
ponto da grade lógica em micrômetros. Poses fracionárias sem desvio certificado
conservam a rota e podem chegar a Hold. **Enter** tenta retomar após limpar a causa.
A obstrução global sintética bloqueia também a alternativa.
O estágio de recuperação e o limite de um segundo do retry voltam à janela
normal do aliado após 0,10 m de avanço confirmado na rota. O checkpoint
conserva o progresso parcial para essa decisão. Pausa e espera contínua
conservam o estágio.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Test-NavigationTrial.ps1 -SkipBuild -SkipChecks -NorthReturn -Screenshots -Interpolated -OutputDirectory artifacts/navigation/n04-return
```

O smoke gráfico usa o percurso N automático e pedidos com dois tokens. Nas
verificações de domínio, `northReturn` em `checks.json` inclui o percurso real
para leste, o espelho para oeste, pausa/restore e replay no pedido, ocupação,
reunião e Hold, e o desvio útil nos dois portais diante de um corpo vivo parado.

### Calibração e limites para revisão

O orçamento inicial de 8.192 expansões foi medido: uma fronteira fria excedeu
180 ms. O padrão do piloto foi calibrado para **512 por rodada de 100 ms**, ainda
dentro do teto C2 de 8.192. A alternativa foi verificada com uma grade nova e
termina sem estourar o timeout de Pending de 2 s. `checks.json` conserva a
comparação fria entre 8.192 e 512, percentis e máximos; o custo de construir
máscara/grade aparece separado. Não prometer 30/60 FPS pelo orçamento lógico.

O ensaio torna explícitas estas diferenças que exigem revisão antes de C3-B:

- A escolha macro cobre a janela em J0. O retorno ordenado em N usa os corredores
  e postos cotados do ensaio. Uma falha sem continuação certificada mantém Hold.
- A sonda de morte usa retirada autoritativa direta no timestamp da fixture.
  Impacto, HP, cancelamento de ação do morto e feedback pertencem à integração
  de combate. O resíduo terminal histórico R71-1 continua registrado.
- O desvio de N usa candidatos locais e retorno ao destino. Postos alternativos
  de combate e seleção de contorno após uma falha geral continuam pendentes.
- Checkpoints são clones em memória no mesmo grafo; rejeitam hash/geração ou
  instância divergente. Não são DTO persistente nem migração de save.
- Máscara de navegação do ensaio usa os três raios aliados de 0,35 m. A consulta
  geométrica aceita outros raios e há check de 0,65 m, mas a segunda máscara e
  navegação do Capataz não estão integradas.
- Câmera ortográfica a 55°, yaw fixo de 45° no incremento visual, zona de 0,75 m, lead até 1 m, suavização 6/s e zoom
  4/s; maior extensão do chão limitada a 8–14 m. Usa viewport real e registra
  objetivos/placas fora do quadro. O ensaio de largura integral 976×180 falhou:
  cortava corpos nas curvas. A solução do piloto mantém 180 px de altura e usa
  viewport 640×180 centralizado na janela 1000×320, com faixas laterais. Não é
  a barra nativa/HUD: sua eventual integração exige decisão de UI/UX. O relatório
  conta corpos e placas separadamente. Não certifica legibilidade, input humano,
  DPI físico ou gate 30-C.

Os smokes padrão usam avanço fixo de 50 ms por frame. A opção `-Interpolated`
usa 16.667 µs por frame. `render.json` mede navegação e apresentação por frame
e detalha clone/restore no corredor e no terminal.
Capturas sincronizadas e aquecimento podem gerar outliers; o JSON descreve o
método e separa a jornada das fixtures de falha. Sem benchmark geral, sessão de
20 minutos, medição de consumo energético ou aceite independente.

### Restante de C3

Referência provisória acolhida pelo Director após GAMELAB-69: **7–13 dias de
engenharia** do restante, incluindo 3–6 dias de pré-requisitos, sujeita a nova
estimativa após a revisão deste corretivo. Não é prazo comprometido do corretivo;
exclui revisão/espera, C4/C5, assets finais e gates humanos. Os gargalos medidos são trabalho
de busca frio e extensão vertical disponível em compacto, não HP/economia.

O piloto fica para revisão na GAMELAB-64, que permanece in_progress. Não libera
C3-B, migração Stage/Vitals, C4/C5 ou os 48 casos completos de C2. Preservação
seletiva de VFX aliado e evento anterior à primeira amostragem continuam como
requisitos da integração futura, junto aos oráculos 29/30 e à revisão humana 30-C.
