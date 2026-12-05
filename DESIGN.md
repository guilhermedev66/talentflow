# DESIGN.md — design system atual do TalentFlow (Angular)

Descreve apenas o que existe no código em 2026-12-05. É um sistema **mínimo e neutro**, propositalmente sem identidade visual: o redesign definitivo é uma etapa posterior (ver `docs/FRONTEND_HANDOFF.md` e `docs/DESIGN_REFERENCES.md`). Nenhuma biblioteca de UI externa está instalada.

## Onde está
| O quê | Arquivo |
|---|---|
| Tokens (CSS custom properties em `:root`) + estilos globais | `web/src/styles.scss` (única folha global) |
| Componentes visuais finos | `web/src/app/shared/ui/` (`alert.ts`, `field.ts`, `state.ts`, `page.ts`, `focus-invalid.ts`) |
| Textos (pt-BR) | `web/src/app/core/i18n/pt-br*.ts` |

Estilos de componente são inline (`styles:` no `@Component`) e só usam `var(--token)`. Orçamento do build: 4 kB (aviso) / 8 kB (erro) por estilo de componente.

## Tokens (`:root`)
**Cores:** `--color-text #1a1d21`, `--color-text-muted #4a5260`, `--color-bg #ffffff`, `--color-surface-alt #f3f5f8`, `--color-border #c4cad4`, `--color-primary #0b5cad`, `--color-primary-contrast #ffffff`, `--color-danger #a4161a`, `--color-danger-bg #fdecec`, `--color-success #1b6e3c`, `--color-success-bg #e8f5ec`, `--color-info-bg #eaf2fb`, `--color-focus #ffbf47`.
Contraste: o comentário no código registra texto/branco 16:1 e primário/branco 6,6:1; os demais pares (success, danger, muted) **não foram medidos** formalmente.

**Tipografia:** `--font-family` (pilha de sistema: system-ui, Segoe UI, Roboto), `--font-size-base 1rem`, `-sm 0.875rem`, `-lg 1.25rem`, `-h1 1.5rem`, pesos `--font-weight-normal/strong/bold` (400/600/700), `--line-height-base 1.5`. Não há fontes web carregadas. Para trocar a fonte, altere `--font-family` e adicione o `@font-face`/link.

**Espaçamento:** `--space-1 .25rem`, `-2 .5rem`, `-3 .75rem`, `-4 1rem`, `-6 1.5rem`, `-8 2rem`.
**Raio:** `--radius-sm 3px`, `-md 6px`, `-lg 12px`. **Borda:** `--border-width 1px`.
**Sombras:** `--shadow-sm`, `--shadow-md`. **Movimento:** `--transition-fast 120ms`; `prefers-reduced-motion` desliga animações.
**Layout:** `--content-width 64rem` (largura de `main`).

## Breakpoints
CSS não aceita `var()` em `@media`; valores literais: **40rem** (mobile; cabeçalho empilha e `main` reduz padding) e **64rem** (largura de conteúdo). Existe um único `@media (max-width: 40rem)` em `styles.scss`.

## Iconografia
Não há ícones nem biblioteca de ícones. Toda a interface é textual.

## Componentes existentes
| Seletor | Função | Inputs |
|---|---|---|
| `tf-alert` | mensagem em bloco; `role="alert"` para erro, `status` para os demais | `kind`: `error` \| `info` \| `success` |
| `tf-state` | região assíncrona; `aria-busy` em loading, `role=alert` em error | `kind`: `loading` \| `empty` \| `error` \| `success` |
| `tf-page` | layout de página: `<h1>` + slot `[tfPageActions]` + conteúdo | `heading` |
| `tf-field` | rótulo + controle projetado + erro acessível (cliente e servidor) | `label`, `control`, `forId`, `serverErrors` |
| `FocusInvalidDirective` (`form[tfFocusInvalid]`) | foca o primeiro campo inválido no submit | — |
Classes globais: `.tf-header`, `.tf-brand`, `.tf-skip` (skip link), `.tf-row`, `.tf-list`, `.tf-card`, `.tf-prewrap`, `button.tf-link`.

**Adoção atual:** `tf-state`/`tf-page` estão aplicados somente em `features/public/jobs-list.ts`. As demais páginas ainda usam `tf-alert` e `<p>` próprios para loading/empty; migrá-las é trabalho pendente (mecânico, sem mudar lógica).

## Estados interativos
Foco: `:focus-visible` com contorno de 3px `--color-focus` (global). `button:disabled` opacity .6. Não há estilos `:hover`/`:active` definidos — lacuna conhecida para o redesign.

## Padrões de layout
Cabeçalho (`app.ts`) + `<main>` centralizado de `--content-width`. Portais têm shells próprios (`candidate-shell.ts`, `org-shell.ts`). Listas usam `.tf-list`; formulários, `tf-field`.

## Regras para substituir ou estender
1. Mudar aparência = editar valores de tokens em `styles.scss` e/ou o `template`/`styles` dos componentes de `shared/ui`. Não renomear `selector` nem `input()`s.
2. Nenhuma página pode ter cor, espaçamento ou raio literal; usar token. Novo token entra em `:root` **e** neste documento.
3. Não usar `[innerHTML]` nem `bypassSecurityTrust*` (regras ESLint anti-XSS do projeto).
4. Manter `role`/`aria-*`, o skip link, `:focus-visible` e `prefers-reduced-motion`.
5. Biblioteca externa (PrimeNG, Material, Spartan): ver `docs/DESIGN_REFERENCES.md`; encapsular sempre dentro de `shared/ui`.
6. Depois de qualquer mudança: `npm run lint`, `npm test -- --watch=false`, `npm run build` e `./scripts/e2e/run.sh`.
