# M9 — Hardening

**Estado:** especificação para revisão independente de segurança. M9 não declara conformidade integral com a LGPD nem autoriza produção antes dos gates operacionais aplicáveis.

## Objetivo e regras

Fechar ou aceitar formalmente, com evidência, ressalvas abertas de M1–M8; validar controles de borda e operação; e tornar verificáveis build, testes, segredos, dependências, armazenamento e recuperação.

- Findings que revisões finais declaram fechados continuam fechados. Itens antigos abaixo formam uma fila de reconciliação: conferir o código e as reverificações atuais antes de alterar; não reabrir correção comprovada.
- Corrigir somente findings reproduzíveis ou lacunas de cobertura confirmadas. Registrar risco adiado com responsável, limite operacional e data de revisão.
- Não colocar PII, currículo, tokens, e-mails, segredos, IP completo ou texto de exceção em auditoria/CI/logs.
- A ordem de locks começa por Organizations; nenhuma mudança pode introduzir lock anterior nem ciclo com a ordem vigente em SECURITY.md.
- As ondas têm propriedade de arquivos disjunta. Cruzamentos de propriedade devem ser coordenados antes da implementação.

**BLOCKER** impede exposição pública/produção. **IMPORTANT** é necessário para fechar hardening e permitir escala segura. **OPTIONAL** melhora desempenho ou defesa em profundidade e requer decisão registrada.

## Onda 1 — Inicialização, proxy e superfície HTTP

**Prioridade:** BLOCKER para configuração de produção; IMPORTANT para uniformidade de headers/respostas.

**Arquivos exclusivos:** src/TalentFlow.Api/Program.cs, src/TalentFlow.Api/appsettings.json, src/TalentFlow.Api/appsettings.Development.json, novo StartupConfiguration.cs, novos testes StartupHardeningTests.cs e HttpBoundaryTests.cs, docs/SECURITY.md.

**Escopo vinculante**

- Configurar ForwardedHeaders antes de autenticação, rate limiting, redirecionamento e criação de URLs. Confiar somente em KnownProxies/KnownNetworks explícitos; nunca aceitar cabeçalhos de qualquer origem. Falhar no startup fora de Development/Testing se a topologia exigir proxy confiável e a lista não estiver configurada. IP, host e esquema não podem derivar de cabeçalho não confiável.
- Validar no startup AllowedHosts, Storage:Root, Jwt:SigningKey/issuer/audience, chaves AES-GCM atuais e anteriores: formato, comprimento, IDs distintos e ausência de defaults fracos. Configuração ausente/inválida em Staging/Production falha antes de servir. Proibir geração automática de chaves nesses ambientes.
- Aplicar X-Content-Type-Options, Referrer-Policy, CSP adequada à API, Cache-Control: no-store em autenticação/dados privados e HSTS somente sob HTTPS na camada definida. Testar CSP com o frontend/documentação.
- CORS usa origens exatas e falha fechado; nunca AllowAnyOrigin com credenciais. Swagger/OpenAPI fica desligado por padrão em produção; exposição necessária exige decisão explícita, autenticação/autorização e restrição de rede.
- Alinhar 404/429/erros ao Problem Details, sem stack traces, configuração, segredo ou dados de tenant. Restringir health/ready à infraestrutura ou defendê-lo de abuso.
- Testes de processo/startup cobrem AllowedHosts, Storage:Root, chave JWT, chave AES, scanner, CORS e proxy em Development, Testing, Staging e Production.

**Aceite/testes**

1. Matriz de startup prova que configuração ausente, default, malformada ou insegura falha em Staging/Production e que configuração válida inicia; verificar explicitamente os valores acima, não apenas o binder.
2. Testes HTTP provam que X-Forwarded-For/Proto/Host de origem não confiável não altera IP/esquema/host; proxy confiável funciona e limiter recebe IP já validado.
3. CORS testado para origem aprovada/desconhecida/null, credenciais e preflight; headers testados em sucesso, erro, 404, 429 e health; Swagger desligado em produção.
4. Teste de erro de produção confirma ausência de stack trace/segredo; readiness não revela detalhes internos.

**Ação humana:** informar CIDRs/IPs reais dos proxies, hostnames de produção e decisão sobre Swagger; validar CSP/headers no gateway e no frontend.

## Onda 2 — E-mail, confirmação de endereço e convites

**Prioridade:** BLOCKER para ativar e-mail/convites em produção; IMPORTANT para cobertura e modo local.

**Arquivos exclusivos:** INotificationSender.cs, novo EmailNotificationSender.cs, novo EmailProviderOptions.cs, novo EmailConfirmationService.cs, AuthController.cs, InvitationsController.cs, novo EmailRegistration.cs, novos EmailVerificationTests.cs, EmailDeliveryTests.cs e EmailProviderOptionsTests.cs. Program.cs pertence à Onda 1; integração das options ocorre pelo proprietário da Onda 1, sem edição concorrente.

**Escopo vinculante**

- Implementar adaptador real de INotificationSender. Não persistir/logar token bruto, destinatário, conteúdo sensível ou credenciais. Links usam origem canônica configurada, nunca Host do cliente.
- Fake em Testing e sink explícito em Development. Em Staging/Production, provedor/configuração/credencial ausente falha no startup. Proibido fallback silencioso para log/console ou sucesso fictício.
- Confirmar posse do e-mail no registro e convite: token aleatório, uso único, prazo limitado, hash armazenado, comparação segura e tentativas limitadas. Não autenticar nem criar membership antes da confirmação; respostas não enumeram contas.
- Outbox é durável/idempotente; enviar fora da transação de negócio; lease e tentativas limitadas; conteúdo mínimo, sem snapshots, avaliações ou currículos.

**Aceite/testes**

1. Testes de integração cobrem e-mail não confirmado, token inválido/expirado/reutilizado, endereço divergente e concorrência (uma aceitação); respostas uniformes.
2. Fake sender comprova envio após commit e idempotência em retry; falha de provedor é recuperável sem PII em logs/auditoria/resposta.
3. Startup/options comprovam fail-closed em Production/Staging e fake/sink somente em Development/Testing.
4. Provar que token bruto não aparece em banco, auditoria ou logs e links usam domínio canônico.

**Ação humana:** escolher provedor, provisionar segredo em secret manager, validar domínio/DNS SPF/DKIM/DMARC, limites/reputação, origem de links e política de abuso/bounce. Sem isso, manter envio desligado.

## Onda 3 — Rate limit, manutenção e desempenho

**Prioridade:** IMPORTANT antes de várias réplicas; BLOCKER se multi-réplica exposta não tiver quota compartilhada ou restrição equivalente.

**Arquivos exclusivos:** novo DistributedRateLimiter.cs; RetentionMaintenanceQueries.cs; AncillaryRetentionService.cs; CandidateAssessmentQueries.cs; CandidateInterviewQueries.cs; PublicJobQueries.cs; InterviewService.cs; InvitationService.cs; QuestionnaireService.cs; JobRules.cs; Job.cs; ApplicationDbContext.cs se necessário; migrations novas; novos DistributedRateLimitTests.cs, AncillaryRetentionConcurrencyTests.cs, QueryShapeTests.cs e SearchPlanTests.cs.

**Escopo vinculante**

- Implementar limiter distribuído com backend compartilhado, quotas por política/identidade/IP confiável e comportamento documentado/fail-closed ou degradado estritamente limitado na indisponibilidade. IP vem apenas da Onda 1.
- Se backend não for provisionado, impor single-instance: uma réplica, autoscaling desabilitado e documentação explícita de quota independente por instância. Essa alternativa não autoriza multi-réplica irrestrita.
- Fechar M8 O1/O2: excluir refresh tokens em instruções seguras e transação curta; sem CTE não referenciada que atualize linhas também removidas. Claim por família quando necessário e SKIP LOCKED. Emitir no máximo um retention.ip.cleared sumarizado por lote com mudanças efetivas.
- Eliminar N+1 das listagens de entrevistas e export de assessments; timeout coerente. Aplicar limite explícito de request a escritas de entrevistas/convites e rejeitar query params não suportados, preservando precedência de autorização/404.
- Avaliar busca pública COUNT(*) + ILIKE com índice pg_trgm ou tsvector e migration compatível. Manter teto, timeout e filtro de vagas publicadas; validar extensão/permissões do Postgres alvo.
- Verificar planos/índices de pipeline, auditoria e admin; registrar baseline de consulta/latência sem dados pessoais. Índice novo só após EXPLAIN (ANALYZE, BUFFERS) em dados sintéticos representativos.
- Contenção de quotas e mutações respeita Organizations primeiro; medir lock/contention sem sacrificar isolamento por tenant.

**Aceite/testes**

1. Testcontainers com duas instâncias demonstram quota compartilhada e reset; falha do backend segue política definida. Alternativa single-instance bloqueia segunda réplica ou expõe estado incompatível e impede tráfego.
2. Dois workers concorrentes cobrem cadeia predecessor/substituído, claim, retry, idempotência e batches de expurgo; sem deadlock/referência quebrada. No máximo uma auditoria sumarizada por lote e nenhuma se nada mudou.
3. Testes de query shape fixam consultas máximas para página/lista/export, sem N+1; verificam paginação e tenant isolation.
4. Migration aplica/reverte no Postgres suportado; plano demonstra índice relevante e benchmark registra p95/timeout antes/depois em dados sintéticos.
5. Testes de limite de body, query params e precedência/status protegem contratos existentes.

**Ação humana:** provisionar backend de limiter e definir quotas, ou aprovar single-instance; aprovar extensão Postgres e janela/capacidade de migration.

## Onda 4 — ClamAV, CI e recuperação

**Prioridade:** BLOCKER antes de produção com upload; BLOCKER para release sem CI e restore testado.

**Arquivos exclusivos:** novo .github/workflows/ci.yml; .github/dependabot.yml se adotado; docker-compose.yml; .env.example; novo docs/OPERATIONS_M9.md; scripts/backup/backup.sh e restore-check.sh se necessários; novos ClamAvComposeTests.cs, BackupRestoreTests.cs e SecretAndDependencyGateTests.cs.

**Escopo vinculante**

- Disponibilizar ClamAV real em docker compose --profile scan, sem rede pública e sem acesso aos dados privados da aplicação. Validar protocolo real: saudável, EICAR, infectado, timeout, daemon indisponível, resposta inválida/truncada e retry. Produção falha fechado sem scanner conforme política M4.
- GitHub Actions em PR e branch principal executa restore/build, arquitetura/unit/integration em PostgreSQL/Testcontainers, testes com Docker/ClamAV em job obrigatório quando necessário, secret scan e dependency vulnerability scan. Política de severidade/exceções tem justificativa e expiração. Artefatos não contêm dados/segredos.
- Workflow sem segredos de produção, com permissões mínimas de GITHUB_TOKEN e actions/dependências pinadas. Branch protection é gate humano/remoto.
- Backup consistente de PostgreSQL e objetos AES-GCM inclui KeyId e todas as chaves necessárias; cópias criptografadas, acesso mínimo e localização separada. Nunca guardar chave junto ao backup.
- Exercício de restore em ambiente isolado: banco + binários + chaves compatíveis; validar hash/descriptografia, migrations, login, download e scan; registrar RPO/RTO medidos. Definir rotação e recuperação sem perder a única chave utilizável.
- Storage local não pode ser compartilhado entre réplicas. Até provedor privado/KMS, documentar single-instance e separação entre chave e volume. Object storage/KMS gerenciado é escolha de deployment, não se presume entregue pela spec.
- CI deve executar testes de startup da Onda 1, e-mail da Onda 2 e Testcontainers. Servidor TCP falso não conta como ClamAV real.

**Aceite/testes**

1. docker compose --profile scan config passa; integração usa daemon ClamAV real e EICAR, além de timeout/unavailability/fail-closed. Download exige scan limpo e hash/tamanho válidos.
2. Workflow real no GitHub em PR e branch principal mostra build/test/secret/dependency checks obrigatórios. Testes controlados comprovam que falhas bloqueiam sem imprimir segredo.
3. Restore completo em ambiente isolado registra hashes, versão e RPO/RTO, sem chave/PII no relatório. Runbook lista recuperação, rotação, validação e interrupção segura.
4. Não declarar executado em produção quando só houve teste local.

**Ação humana:** criar/conectar remoto, habilitar Actions/secrets/branch protection/permissões; escolher scanners; provisionar ambiente isolado e aprovar RPO/RTO e política de backup.

## Inventário consolidado de M1–M8

A tabela reúne ressalvas abertas ou aceitas registradas em ROADMAP, MEMORY, SECURITY e docs/security/*_CODE_REVIEW.md. Antes de corrigir, reconciliar com código e reverificações: achados finais declarados fechados não reabrem automaticamente. Findings BLOCKER/IMPORTANT de M1–M8 já fechados ficam fechados.

| Origem | Ressalvas a verificar/decidir | Prioridade/destino |
|---|---|---|
| M1 | O1: contrato Problem Details/404 e acoplamento do middleware; O2: FKs ausentes na migration inicial; O3: validação/CORS/auditoria/logs; O4: timing de login (hash dummy existe; sem teste temporal determinístico); O5: fallback de connection string e validação JWT no startup; N7: teste de AllowedHosts em Production. R1: corrida refresh/logout/logout-all; R2: IP atrás de proxy e readiness sem throttling; R3: limiter por instância, exposição de refresh token ao cliente, política de IP e rotação JWT. Onboarding com adição direta por e-mail foi risco aceito até convite com aceite explícito do M7: confirmar comportamento atual. | Startup/proxy BLOCKER Onda 1; concorrência/FKs se reproduzidos IMPORTANT; quota/limites e token documentados IMPORTANT; Onda 3. |
| M2 | N1: cdOffset + cdSize == eocd, Data Descriptor e rangeEnd <= cdOffset. N2: bytes extras após BFINAL e teste startup Storage:Root. O2: alocação LOH em upload; O3: storage/symlinks/permissões; O4: GET sem limiter, ETag fraco, consulta duplicada/documentação. O1 bidi/macro consta como fechado na reverificação; confirmar sem reabrir. R1: arquivos aninhados em DOCX; R2: consistência PostgreSQL/filesystem local; N3: compatibilidade ZIP legado fail-closed. | N1/N2 e storage IMPORTANT; LOH/desempenho na Onda 3/4; manter R1/R2/N3 aceitos com gatilho de revisão. |
| M3 | O1: normalização Unicode/invisíveis e título fora da heurística; falsos positivos em anúncios afirmativos PCD. O2: COUNT + ILIKE sem índice textual e timeout consistente. O3: Favorites captura DbUpdateException ampla como 204. O4: TOCTOU e FKs OrganizationId em filhos. O5: docs/contratos. O6: consumo duplo de quota do limiter encadeado. | O3/O4 IMPORTANT se ainda reproduzidos; busca/limiter Onda 3. Decisão sobre PCD exige ação humana; não mudar regra sem aceite de produto. |
| M4 | N1: limpeza de ResumeScanService._retryAfter/backoff; N2: AllowSkipped com allowlist Development/Testing. O1: CanShowContact público; O2: classe de queries mistura escopo candidato e scanner; O3: HOL/retry de scanner (parcialmente tratado); O4: ApplicationEvent protegido só no ChangeTracker e FKs ausentes; O5: Retry-After, sentinela If-Match, enum +1, idempotência/corpo; O6: docs. ClamAV real é gate Onda 4. | Scanner BLOCKER para produção; integridade/autorização IMPORTANT; demais conforme reprodução e impacto. |
| M5 | M5-OPT-001..003: precedência 400/404 em stages/order, displayName nulo em respostas de criação, janela única/paginação de Kanban. O2: direção de ordenação/parâmetros proxy; O3: sentinela IfMatch e contagem integral de etapas. O1 conflito de interesse foi reportado fechado em M6; preservar regressão. | Contrato/autorização IMPORTANT se reproduzido; outros OPTIONAL após decisão. |
| M6 | O1: expiração global cross-tenant disparada por GET; O5: N+1 no export, timeout e teto de 200 atribuições abertas sem lock; O6: TakesQuestionnaire em archive/retire/discard; O7: contenção FOR NO KEY UPDATE em Organizations e documentação. O2/O3/O4 foram reportados fechados na reverificação. | Ownership IMPORTANT; query/performance/contenção Onda 3 com perfil e ordem de locks. |
| M7 | O1: N+1 em listagens de entrevistas; O2: limites de body em entrevistas/convites; O6: rejeitar barra invertida em MeetingUrl; O7: SKIP LOCKED no reaper de poison pills e doc de locks. O3/O4/O5 foram reportados fechados. E-mail real/verificação é Onda 2. | O6 e reaper IMPORTANT; query/request sizing Onda 3. |
| M8 | M8-ADV-002/003 aceitos: diferença entre janelas sobrepostas e overview menos funil. R1: remover membership residual de admin inativo; R2: eventos de nota apagada; R3: atomicidade de cancelamento/slots; O1: CTE refresh token; O2: auditoria 1:1 de IP limpo; O6b: inventário de locks em SECURITY; O6c: contrato AuditAllowlist. O3/O4/O5/O6a e B1/I1–I4 foram reportados fechados. Storage local sem object storage/KMS/rotação gerenciada permanece limitação. | O1/O2 e atomicidade IMPORTANT conforme risco; R1–R3/O6b/c reconciliação. Riscos analytics aceitos somente com RBAC atual; reabrir se os dados forem expostos a outros papéis. KMS/objeto exige decisão humana. |

Outros itens transversais: limiter em memória permanece até backend distribuído ou single-instance imposto; CI só conta após execução em remoto real; ClamAV TCP falso não valida daemon real; symlink tests skipped no Windows devem executar no Linux CI; migrations/extensões precisam ser validadas no Postgres alvo. Decisões sobre anúncios PCD e download de currículo independente da visibilidade devem ter proprietário e aceite humano.

## Matriz transversal de segurança

Em cada onda, revisão read-only deve separar autenticação de autorização e cobrir RBAC, ownership, tenant isolation/IDOR, rotas anônimas, enumeração, confiança em IDs/roles/permissões do cliente, secrets, logs/erros, uploads/downloads, CORS/JWT/headers/proxy/rate limiting, locks, retenção/restore e migrations. Findings devem ter evidência concreta, impacto, severidade BLOCKER/IMPORTANT/OPTIONAL e teste de regressão aplicável. Não tratar hipótese como vulnerabilidade.

## Perguntas para a revisão de segurança

1. Os proxies confiáveis correspondem exatamente à topologia e é impossível forjar IP/host/esquema por conexão direta?
2. Startup falha fechado para AllowedHosts, Storage:Root, JWT, chaves AES, scanner, e-mail e limiter em cada ambiente?
3. E-mail é confirmado antes de membership/acesso? Tokens e destinatários estão ausentes de banco, logs, auditoria e respostas?
4. O limite é distribuído e compartilhado ou single-instance está efetivamente imposto? O que ocorre se o backend cair?
5. Busca, entrevistas e export têm planos, timeouts e contagem de consultas aceitáveis no volume projetado?
6. Expurgo concorrente não cria deadlock, referência quebrada ou auditoria por linha? É idempotente?
7. O scanner testado é ClamAV real via compose? EICAR, timeout, indisponibilidade, resposta inválida, hash e download falham fechados?
8. Backup/restore inclui banco, binários e chaves necessárias, separados e restritos? Qual RPO/RTO foi medido?
9. Riscos aceitos (analytics M8-ADV-002/003, ZIP, heurística PCD, storage local, limiter single-instance) têm responsável, mitigação e gatilho de reavaliação?
10. Workflow remoto executou secret scan, dependency scan, testes e branch protection? Quais exceções têm prazo/responsável?
11. Operação evita alegar conformidade integral com a LGPD e identifica responsabilidades e decisões que permanecem humanas?


## Decisões vinculantes pós-revisão (2026-12-02)

`docs/security/M9_DESIGN_REVIEW.md` é adotado INTEGRALMENTE (B1–B6, I1–I6, O1–O4); em conflito com o texto acima, a revisão prevalece, inclusive sobre propriedade de arquivos e ordem de migrations (uma migration por vez, dono único do ApplicationDbContext por onda). Itens que dependem de ação humana (remoto GitHub/Actions, provedor e credenciais de e-mail, CIDRs de proxy, backend de limiter) ficam NOT RUN/desligados e documentados; nada é declarado coberto sem execução real.

## Execução (2026-12-02)
- Faixa A (Codex): Onda 1 completa (Program.cs, StartupConfiguration, headers, CORS, ForwardedHeaders, testes de startup) + correções B5 de código (ClamAvScanner, ResumeScanService, RecruiterApplicationsController allowlist) e hardening do docker-compose (O2).
- Faixa B (Claude Fallback): fechamento de OPTIONAL sem schema e sem Program.cs: MeetingUrlRules `\` (M7 O6), N+1 de entrevistas (M7 O1), RequestSizeLimit + query params desconhecidos com precedência 401/404 → 413/400 (I6/M7 O2), SKIP LOCKED/LIMIT no reaper (M7 O7), expiração M6 O1 escopada ao usuário, M8 R1/R2/R3.
- Depois: Onda 2 (e-mail), Onda 3 (limiter/índices), Onda 4 (CI/ClamAV/backup) conforme dependências humanas.
