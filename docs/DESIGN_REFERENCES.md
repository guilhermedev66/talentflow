# Referências de design (NÃO implementadas)

**Nenhuma das referências abaixo foi usada no código.** São candidatas para o refinamento visual posterior; não foram sequer avaliadas tecnicamente nesta sessão (conteúdo dos sites não foi analisado).

| Referência | Uso provável |
|---|---|
| https://styles.refero.design/ | inspiração de estilos/paletas |
| https://www.inspora.design/ | inspiração visual |
| https://spell.sh/ | referência (natureza do site não verificada) |
| https://www.spartan.ng/ | primitivos Angular headless (a11y) + Tailwind |
| https://primeng.org/ | biblioteca de componentes com theming por tokens |
| https://material.angular.dev/ | Angular Material/CDK, theming M3 |

## Como incorporar
1. **Referência visual/prompt de design:** traduzir para valores de tokens em `web/src/styles.scss` (cores, fonte, raios, sombras) e documentar em `DESIGN.md`. Não copiar assets sem verificar licença.
2. **Biblioteca de componentes (PrimeNG/Material/Spartan):** instalar em `web/`, e **envolver** cada componente externo em um componente de `shared/ui` com os mesmos `selector`/`input()`s atuais (`tf-alert`, `tf-field`, `tf-state`, `tf-page`). As páginas não importam a biblioteca diretamente — assim trocar de biblioteca não toca nas funcionalidades.
3. **Tailwind (se Spartan):** exige configuração de build; avaliar conflito com os tokens CSS atuais e com o orçamento de 500 kB/1 MB.
4. **Verificar sempre:** tamanho do bundle, acessibilidade (foco, ARIA, contraste), `npm audit --omit=dev`, regras anti-XSS e os testes E2E. Registrar em `DESIGN.md` o que passou a existir e só então marcar a referência como implementada aqui.
