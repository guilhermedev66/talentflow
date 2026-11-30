# MEMORY
- WSL: `docker` não existe; usar `docker.exe` (Docker Desktop precisa estar rodando). `dotnet` é o SDK do Windows.
- Mvc.Testing deve ser versão 10.x (o padrão do NuGet pode resolver uma versão antiga e incompatível).
- O hook de segurança do Claude Code bloqueia `rm` com glob e heredocs grandes no Bash; usar Write/Edit para arquivos.
- Maestri: comunicar com agentes via CLI `maestri ask "Nome" ...` / `--batch` (Bash timeout alto; não reenviar em timeout, usar `maestri check`). Shell é terminal puro: `maestri ask Shell --raw 'cmd\n'`. Nomes têm travessão: "Codex — Backend".
- Testcontainers funciona via dotnet do Windows + Docker Desktop (npipe); xunit aqui é v2 (IAsyncLifetime retorna Task).
- Testes de arquitetura leem ProjectReference do csproj (assembly refs não servem: o compilador descarta refs não usadas).
- `.env` local (gitignored) tem a senha do Postgres do compose.
