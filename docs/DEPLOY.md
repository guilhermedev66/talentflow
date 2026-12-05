# Deploy — estado real (2026-12-05)

**Status: NÃO publicado.** Nenhuma URL real existe. Não há Render, Neon nem Vercel configurados; nenhum teste foi feito em ambiente publicado.

## Evidências
- `gh run list`: último push (`650b840`) com CI **success**. Um push anterior (`ca0ef9c`) falhou e foi corrigido no commit seguinte.
- `vercel whoami`, `render whoami` → *unauthorized*; `neonctl me` → sessão expirada (`invalid_grant`). Login é interativo (OAuth), fora do que o agente pode fazer sozinho (protocolo: autenticação manual = pedir ao dono).
- Antes desta sessão não havia Dockerfile nem configuração de hospedagem; foram adicionados `Dockerfile` (API) e `web/vercel.json` (SPA). **Ambos sem teste de build/execução** (build de imagem não rodado).

## Por que o deploy gratuito não é trivial sem enfraquecer proteções
Em Production a API **se recusa a iniciar** sem (código em `StartupConfiguration.cs`, `EmailSettings`, `ScannerRegistration`):
- `ConnectionStrings:DefaultConnection` (Postgres; Neon é compatível em princípio, não validado — extensão `btree_gist` das exclusões de entrevista e coluna `xmin` precisam ser conferidas em banco real);
- `Jwt:Issuer/Audience/SigningKey` (≥32 bytes, sem placeholders), `AllowedHosts` explícito (sem `*`);
- `Storage:Root` + `Storage:Encryption:Key/KeyId` — armazenamento local em disco **persistente** (planos gratuitos de PaaS costumam não ter disco persistente);
- **scanner ClamAV real** (daemon próprio, não existe em plano gratuito);
- **SMTP real** com remetente e URL pública HTTPS (`Email:*`);
- `Proxy:Mode`/`KnownProxies` atrás de proxy; rate limit é em memória (instância única).
Desativar scanner, e-mail ou criptografia para "caber" no plano gratuito seria desligar proteções; não foi feito.

## Caminho para publicar (exige o dono)
1. Autenticar: `vercel login`, `render login`, `neonctl auth` (interativo).
2. Decidir hospedagem da API com disco persistente + ClamAV (ex.: VM/Docker Compose com `--profile scan`, ou serviço pago — **contratação exige autorização**) e um provedor SMTP.
3. Aplicar migrations (`dotnet ef migrations script` com BOM/CRLF removidos — ver `docs/MEMORY.md`) e conferir `btree_gist`.
4. Definir `Cors:AllowedOrigins` ou usar o rewrite `/api` de `web/vercel.json` (trocar `API_HOST_PLACEHOLDER`).
5. Rodar `scripts/smoke` contra as URLs reais e registrar em `docs/SMOKE_REPORT_*`.
