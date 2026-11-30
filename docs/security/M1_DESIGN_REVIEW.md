# M1 — Revisão de segurança do desenho

**Escopo:** revisão somente da especificação `docs/M1_SPEC.md`; não houve análise de implementação. Findings `RISCO` apontam comportamento que depende de decisões ou detalhes de implementação ausentes e não afirmam vulnerabilidade confirmada. Os testes abaixo são propostas de regressão para o milestone.

## Resumo

- **BLOCKER:** 1 — há conflito entre a regra de criação de organização e o critério de acesso para Candidate.
- **IMPORTANT:** 7 — semântica de revogação JWT, replay concorrente, vinculação de tenant, último administrador, bootstrap PlatformAdmin, rate limiting distribuído/escopo e transporte do refresh token.
- **OPTIONAL:** 4 — enumeração aceita no registro, retenção de IP, headers/CORS e rotação de chaves JWT.

## BLOCKER

### B1 — Regra de criação de organização contradiz o acesso de Candidate

**Evidência da spec:** regra 2: “usuário autenticado cria a org e vira OrganizationAdmin dela”; critério de aceitação: “Candidate não acessa nenhum endpoint de org”. O registro público cria somente Candidate (regra 1), então um usuário recém-registrado é simultaneamente autorizado e proibido de chamar `POST /api/organizations`.

**Impacto:** o contrato permite resultados incompatíveis: promover Candidate a OrganizationAdmin da própria organização, ou negar a operação que a regra 2 promete. Implementador e QA podem codificar critérios diferentes; também fica ambíguo se a role global Candidate muda ou continua separada da membership.

**Correção sugerida:** decidir explicitamente se Candidate pode iniciar uma organização. Se puder, delimitar a exceção a `POST /api/organizations`, preservar a separação entre role global e papel da membership, e ajustar o critério “nenhum endpoint”. Se não puder, restringir a regra 2 a uma classe de usuário elegível e definir como ela é concedida.

**Teste de regressão:** registrar e autenticar um Candidate; verificar o resultado esperado de `POST /api/organizations`, o estado da role global e a membership criada. Cobrir também que a decisão não concede papel em outra organização nem PlatformAdmin.

## IMPORTANT

### I1 — Revogação de access JWT e estado da conta não têm mecanismo definido (RISCO)

**Evidência da spec:** access token dura 15 minutos e contém `sid`; logout revoga família, logout-all revoga todas as sessões, troca de senha/desativação revoga tudo. O critério também exige “token de usuário desativado → 401 na próxima request”. Não está especificado como a validação de cada access token consulta `sid`/revogação ou `IsActive`.

**Impacto:** se o middleware validar apenas assinatura e expiração, access tokens já emitidos podem continuar válidos até 15 minutos após logout, logout-all, troca de senha ou desativação; isso conflita com “invalidam” e com a resposta imediata para usuário desativado.

**Correção sugerida:** definir a semântica de revogação de access token. Para revogação imediata, validar sessão/família e estado ativo em cada request (ou usar versão de segurança/revogação equivalente com consistência definida); alternativamente, documentar explicitamente a janela residual máxima e ajustar os critérios. Não confiar apenas em revogar refresh tokens.

**Teste de regressão:** emitir access token e, separadamente, executar logout, logout-all, troca de senha e desativação; verificar o resultado esperado na próxima chamada protegida e após expiração do cache de estado, se houver.

### I2 — Corrida de refresh pode revogar a sessão que acabou de ser renovada

**Evidência da spec:** “reuso de token já usado/revogado = replay → revogar TODA a família” e “dois refresh simultâneos com o mesmo token → no máximo um sucesso”.

**Impacto:** com duas chamadas simultâneas, uma rotaciona o token e a outra encontra o token antigo usado. Pela regra de replay, a segunda revoga a família inteira, inclusive o token novo retornado pela chamada bem-sucedida. O limite de um sucesso pode ser cumprido e, ainda assim, o cliente terminar sem sessão.

**Correção sugerida:** fixar a semântica de corrida: manter comportamento estrito e exigir single-flight no cliente, aceitando novo login após corrida; ou adotar mecanismo idempotente/janela curta cuidadosamente vinculada à operação. Não tratar silenciosamente toda colisão como sucesso. Especificar a ordem atômica de consumo, criação do sucessor e revogação.

**Teste de regressão:** disparar duas chamadas simultâneas com o mesmo refresh token em PostgreSQL; verificar no banco quantos sucessores existem, qual resposta cada chamada recebe, se a família é revogada e se o token retornado ao vencedor continua utilizável conforme a semântica escolhida.

### I3 — A spec não explicita a vinculação entre tenant do header, ID da rota e gravações (RISCO)

**Evidência da spec:** tenant ativo vem de `X-Organization-Id`, validado por membership a cada request; filtro global do EF e policies avaliadas “contra Membership no banco”; endpoints recebem `{id}` de organização e `{membershipId}`. `OrganizationId` não é aceito do body para decidir tenant.

**Impacto:** não está dito que o ID de organização da rota deve ser igual ao tenant validado, nem como `OrganizationId` é atribuído e validado em inserts/updates. Filtros globais do EF protegem consultas cobertas, mas não definem por si só a segurança de gravações ou caminhos que ignorem filtros/raw SQL. Uma policy que valide o header sem vincular o recurso da rota pode autorizar o contexto errado.

**Correção sugerida:** exigir comparação explícita entre tenant resolvido, ID da rota e ownership do recurso; definir tenant server-side para gravações e rejeitar alterações de `OrganizationId` fora do contexto. Restringir `IgnoreQueryFilters`/SQL administrativo a APIs auditadas com autorização e revisão explícitas; considerar uma guarda de gravação no contexto.

**Teste de regressão:** com membership apenas em A, enviar header A e IDs de rota/recurso de B para GET/PATCH/DELETE; tentar inserir e alterar entidades apontando para B e exercitar qualquer caminho administrativo de bypass. Esperar 404/403 sem leitura ou mutação em B, conforme a política especificada.

### I4 — Proteção do último OrganizationAdmin não define atomicidade (RISCO)

**Evidência da spec:** não se pode rebaixar/remover o último OrganizationAdmin; há operações PATCH de role e DELETE de membership. Não há regra de transação/serialização para a contagem de admins ativos.

**Impacto:** duas operações concorrentes podem observar cada uma mais de um administrador e ambas remover/rebaixar membros distintos, deixando a organização sem admin.

**Correção sugerida:** realizar verificação e alteração em transação com isolamento/lock apropriado por organização, revalidar a contagem no momento da escrita e documentar o comportamento de conflito.

**Teste de regressão:** criar dois admins e tentar simultaneamente remover/rebaixar ambos; confirmar que exatamente um pode deixar de ser admin e permanece pelo menos um admin ativo.

### I5 — Bootstrap de PlatformAdmin em produção precisa de garantias operacionais (RISCO)

**Evidência da spec:** seed por `Seed:PlatformAdmin`, desabilitado por padrão, mas “recusado se Production sem flag explícita”. Não são definidos credencial inicial, uso único, rotação, idempotência nem encerramento do caminho de bootstrap. A política de acesso de PlatformAdmin também não é descrita nos endpoints deste milestone.

**Impacto:** um flag persistente ou reutilizável pode recriar/conservar uma identidade privilegiada sem o operador perceber; credenciais/bootstrap inadequados podem permitir takeover. A ausência de policy explícita pode levar a bypass implícito de tenant em futuras rotas administrativas.

**Correção sugerida:** especificar fluxo de bootstrap único, credencial obtida de segredo externo e não registrada, troca/remoção após uso, idempotência segura e auditoria. Definir policy PlatformAdmin separada e quais operações podem ignorar o filtro de tenant; não inferir bypass apenas da role.

**Teste de regressão:** em produção sem flag, seed falha; com flag, só cria o principal de bootstrap esperado, sem expor segredo em resposta/log; segunda execução não cria nem reativa identidades privilegiadas inesperadas. Verificar que PlatformAdmin não ganha acesso cross-tenant fora de policies explícitas.

### I6 — Rate limit por IP não define compartilhamento entre instâncias nem cobertura fora de auth (RISCO)

**Evidência da spec:** limiter “por IP” em `/api/auth/*`, com exemplos de login/register/refresh; critério testa apenas a tentativa N+1 de login. Não há definição sobre estado distribuído, limites por conta ou operações de membership/organização.

**Impacto:** se cada réplica mantiver contador local, distribuir tentativas entre réplicas pode multiplicar a quota efetiva. IPs rotativos também contornam limites por origem. Convites e alterações de equipe podem sofrer automação abusiva caso não tenham limites próprios.

**Correção sugerida:** definir se o deploy será single-instance ou usar contagem compartilhada quando houver réplicas; manter limites por IP e considerar limites adicionais por conta/ação sem criar bloqueio fácil por terceiros. Definir limites para convites e alterações sensíveis conforme risco operacional.

**Teste de regressão:** exceder a quota em mais de uma instância e verificar limite efetivo; testar login/registro/refresh e, se cobertas, convites e mudanças de membership. Confirmar 429 sem revelar se a conta existe.

### I7 — Transporte do refresh token e defesa CSRF não estão definidos (RISCO)

**Evidência da spec:** refresh token é opaco e armazenado como hash; há endpoint `POST /api/auth/refresh`, mas não se define como o cliente recebe e envia o token (cookie, corpo, armazenamento), nem política CSRF.

**Impacto:** se enviado automaticamente em cookie, chamadas cross-site podem explorar a sessão sem proteção CSRF adequada; se exposto ao JavaScript ou persistido em armazenamento acessível por script, XSS pode extrair uma credencial válida por até 14 dias. CORS sozinho não substitui CSRF.

**Correção sugerida:** definir transporte e armazenamento por tipo de cliente. Para cookie, exigir `Secure`, `HttpOnly`, `SameSite` adequado e defesa CSRF/origin; para bearer no corpo, impedir persistência insegura e nunca colocar token em URL/log. Documentar rotação no cliente e proteção contra XSS.

**Teste de regressão:** enviar refresh cross-site sem proteção e confirmar rejeição no modo cookie; verificar flags do cookie, ausência do token em URL/log/respostas indevidas e que replay mantém a semântica definida.

## OPTIONAL

### O1 — Enumeração de email no registro é uma decisão aceita, com risco residual (RISCO)

**Evidência da spec:** login deve ser genérico, mas registro de email duplicado retorna 409; a enumeração é “aceita e documentada”, mitigada por rate limiting.

**Impacto:** qualquer pessoa pode confirmar se um email está cadastrado. Limite por IP reduz automação simples, mas não elimina enumeração distribuída; isso pode expor presença de candidatos ou recrutadores.

**Correção sugerida:** confirmar que a exposição é aceitável para os dados do produto e limitar detalhes/canais. Se a privacidade exigir, retornar resposta uniforme e confirmar por email. Manter telemetria de abuso sem registrar o email em claro.

**Teste de regressão:** comparar status, corpo e comportamento observável para cadastro novo e duplicado; confirmar que a escolha documentada é estável, e validar rate limit e ausência de detalhes adicionais.

### O2 — IPs são PII e retenção/acesso não estão especificados (RISCO)

**Evidência da spec:** `RefreshToken.CreatedByIp?`; `AuditEvent` contém `Ip`; auditoria registra login, replay e mudanças de organização. A regra de logs proíbe email/senha/tokens, mas não define retenção, acesso, minimização ou mascaramento de IP.

**Impacto:** IP pode identificar ou ajudar a identificar pessoas e permanece em dados de sessão/auditoria sem prazo definido; acesso excessivo ou retenção longa aumenta exposição em incidente.

**Correção sugerida:** definir finalidade, prazo de retenção, controle de acesso e necessidade de IP integral; mascarar ou eliminar IP após a janela necessária. Separar logs operacionais de auditoria e impedir inclusão de credenciais ou payloads.

**Teste de regressão:** inspecionar registros/logs para confirmar que nenhum token/email/senha aparece; validar política de expurgo e acesso para IPs em refresh/auditoria.

### O3 — CORS e headers descrevem um mínimo, sem perfil de produção completo (RISCO)

**Evidência da spec:** CORS usa allow-list configurável e proíbe `*` com credenciais; headers citados são `X-Content-Type-Options`, `Referrer-Policy` e `Cache-Control: no-store` em respostas de auth.

**Impacto:** não se especifica comportamento fail-closed para allow-list vazia/malformada, nem HSTS para tráfego HTTPS ou headers de proteção da UI se API e frontend compartilharem origem. A necessidade depende do modelo de hospedagem; não é vulnerabilidade confirmada pela spec.

**Correção sugerida:** definir origens explícitas por ambiente e falhar fechado; manter credenciais fora de origens não aprovadas. Definir HSTS no edge/servidor HTTPS e, se houver UI servida pela aplicação, CSP e proteção contra framing adequadas.

**Teste de regressão:** origem aprovada recebe CORS esperado; origem arbitrária, `null` e variações de subdomínio não aprovadas são rejeitadas; em HTTPS de produção verificar headers aplicáveis e `no-store` em todos os endpoints de auth.

### O4 — Rotação de chave JWT e pinagem explícita do algoritmo não estão descritas (RISCO)

**Evidência da spec:** exige HS256 e validação de issuer, audience, lifetime e assinatura, com chave de pelo menos 32 bytes sem default no repositório. Não define rotação, `kid`, sobreposição de chaves ou allow-list explícita do algoritmo no validador.

**Impacto:** rotação emergencial pode exigir invalidar todos os tokens ou causar indisponibilidade; configuração permissiva do validador pode divergir da intenção HS256. A spec já fixa HS256, portanto isto é uma lacuna de operação/configuração, não evidência de aceitação de algoritmo inseguro.

**Correção sugerida:** exigir allow-list de HS256 no validador e documentar rotação com identificador de chave, período de transição e revogação de chave comprometida. Manter segredo fora de logs e do bundle frontend.

**Teste de regressão:** token com algoritmo diferente ou assinatura inválida retorna 401; rotação aceita tokens apenas durante a janela definida e rejeita chave antiga após encerramento; scanner não encontra segredo no repositório/bundle.
