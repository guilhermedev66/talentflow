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
