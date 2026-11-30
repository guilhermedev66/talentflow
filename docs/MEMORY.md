# MEMORY
- WSL: `docker` não existe; usar `docker.exe` (Docker Desktop precisa estar rodando). `dotnet` é o SDK do Windows.
- Mvc.Testing deve ser versão 10.x (o padrão do NuGet pode resolver uma versão antiga e incompatível).
- O hook de segurança do Claude Code bloqueia `rm` com glob e heredocs grandes no Bash; usar Write/Edit para arquivos.
