# Regras de domínio

Documento de regras de negócio que o código sozinho não deixa óbvias. Cada milestone acrescenta uma seção.

## M2 — Privacidade e visibilidade de perfis de candidato (regras para o M4)

Estas regras ainda NÃO são aplicadas pelo código (no M2 só o dono acessa o perfil); o M4 deve implementá-las e testá-las.

1. **Perfil é global e pertence ao candidato.** `CandidateProfile` e filhos não são `ITenantEntity` e não pertencem a nenhuma organização. É distinto da conta `ApplicationUser`.
2. **Visibilidade** (`ProfileVisibility`): `Private` (padrão) ou `VisibleToApplied`.
   - `Private`: nenhum recrutador vê o perfil, mesmo havendo candidatura; a candidatura em si mostra apenas os dados enviados no ato (definir no M4 o conjunto mínimo, p.ex. nome e e-mail de contato).
   - `VisibleToApplied`: um recrutador pode ver o perfil somente se existir candidatura **do próprio candidato a uma vaga da organização do recrutador** e o recrutador for membro ativo dessa organização. O vínculo é a candidatura, nunca a organização por si.
3. **Nunca por listagem ou busca.** Não existe endpoint de listagem, busca ou navegação de candidatos. Acesso é sempre a partir de uma candidatura específica, com resposta `404` (não `403`) quando o recrutador não tem direito.
4. **Retirada de candidatura/mudança de visibilidade** passa a valer imediatamente para novos acessos; recrutadores não mantêm cópia do perfil além do que a candidatura registrou.
5. **Currículos para recrutadores:** só após existir verificação antimalware com quarentena (ou CDR). Hoje não há antivírus (ver docs/SECURITY.md); até lá, currículos não são expostos a terceiros. Download sempre por endpoint autenticado e autorizado, com os mesmos cabeçalhos do M2 (`attachment`, nome fixo, `nosniff`, CSP sandbox, `no-store`).
6. **Campos sensíveis não coletados:** data de nascimento, gênero, raça, foto, estado civil, deficiência e religião. Não adicionar sem decisão explícita de produto/jurídico. Texto livre (resumo, descrições) e currículos podem conter dados sensíveis digitados pelo candidato; recrutadores não devem usá-los para triagem automática.
7. **Texto livre é texto puro**; a apresentação deve escapar. Links profissionais nunca são buscados pelo servidor.
8. **Direitos do titular:** exportação (síncrona, exige senha) e pedido de exclusão (pendente, carência de 14 dias, cancelável, idempotente). A execução da exclusão/anonimização, retenção e tratamento de usuários que são OrganizationAdmin ou criadores de organizações (FKs `Restrict`) é responsabilidade do M8. O M4 deve prever o que acontece com candidaturas de um perfil excluído (anonimizar vs. remover) antes do M8.
9. **Retenção:** sem política definida no M2; registros de auditoria guardam apenas ids. Prazos de retenção de perfil, currículos, candidaturas e logs serão decididos no M8.

## M3 — Vagas (Jobs)

1. **Máquina de estados** (única fonte: `JobStateMachine` no Domain): `Draft → Published | Archived`; `Published → Paused | Closed`; `Paused → Published | Closed`; `Closed → Archived`; `Archived` é terminal. Qualquer outra transição é recusada (409). Toda transição grava `JobStatusHistory` (de, para, ator, data, motivo) na mesma transação; o histórico nunca é apagado.
2. **Não existe exclusão de vaga.** O fim de vida é `Archived` (a partir de `Draft` ou `Closed`). O M4 pode assumir que uma vaga referenciada por candidatura continua existindo.
3. **Quem faz o quê:** Recruiter e OrganizationAdmin criam, editam, publicam, pausam, retomam e encerram; **arquivar só OrganizationAdmin** (Recruiter recebe 404). Todas as ações exigem membership ativa em organização ativa.
4. **Publicar (ou retomar de `Paused`) exige:** título, descrição e localização preenchidos, **≥1 requisito**, e `ClosesAt` (se informado) no futuro. Organização ativa.
5. **Edição:** em `Draft`/`Paused` todos os campos; em `Published` só `Description` e `ClosesAt`; em `Closed`/`Archived` nada. Requisitos (criar/editar/remover) só em `Draft` ou `Paused`; máximo 30 por vaga. Toda mutação usa `If-Match`/xmin.
6. **Visibilidade pública:** somente vaga `Published`, **não expirada** (`ClosesAt` nulo ou futuro) e de organização **ativa**. A expiração é avaliada na leitura (sem job em background). `Draft`, `Paused`, `Closed` e `Archived` nunca aparecem em busca nem por id (404 uniforme).
7. **Salário** só é público se `ShowSalary` for verdadeiro; filtros públicos de salário consideram apenas essas vagas e não há ordenação por salário. Moeda por allowlist ISO-4217.
8. **Requisitos e descrição** não podem usar critérios de atributos sensíveis (idade, sexo/gênero, raça/cor/etnia, estado civil, religião, foto/aparência, deficiência, gravidez, orientação sexual, nacionalidade/origem). A checagem é heurística; a revisão humana continua necessária e não há decisão automatizada.
9. **Limites:** 200 vagas não arquivadas por organização; título 120, descrição 10 000, localização 120, requisito 300.
10. **Favoritos:** candidato (role Candidate), máximo 200; só vaga atualmente pública pode ser favoritada (404 caso contrário); favoritar/desfavoritar é idempotente; vaga que deixa de ser pública aparece como indisponível, sem dados.
11. **O que o M4 deve respeitar:** candidaturas só em vaga **aberta** (`Published` e não expirada), verificada dentro da transação da candidatura; nunca depender de exclusão de vaga; manter a vaga resolvida pelo tenant (ou pela consulta pública auditada) e responder 404 para vaga não aberta.
