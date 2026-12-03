import { expect, request as playwrightRequest, test, type APIRequestContext } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import {
  apiUrl,
  assertStatus,
  createPublishedJobApi,
  extractFragmentTokenUrl,
  loginUi,
  mailpitUrl,
  navigateSpa,
  offsetLocalDatetime,
  registerAndConfirmUsers,
  waitForMailText,
} from './e2e-helpers';

let api: APIRequestContext;
let mailpit: APIRequestContext;

test.beforeAll(async () => {
  api = await playwrightRequest.newContext({ baseURL: apiUrl });
  mailpit = await playwrightRequest.newContext({ baseURL: mailpitUrl });
});

test.afterAll(async () => {
  await api?.dispose();
  await mailpit?.dispose();
});

test('admin manages member invitations (token only in #fragment), members, analytics (k=5) and audit log', async ({
  browser,
  page,
}) => {
  const runId = randomUUID().replaceAll('-', '').slice(0, 10);
  const [orgAdmin, invitedRecruiter] = await registerAndConfirmUsers(api, mailpit, [
    { prefix: 'admin-m11', displayName: 'Admin M11' },
    { prefix: 'recruiter-m11', displayName: 'Recrutador M11' },
  ]);

  const adminSession = await loginUi(page, orgAdmin.email, orgAdmin.password);

  // Create disposable organization via /org UI (no reuse of seeded E2E_ADMIN).
  const orgName = `Org M11 ${runId}`;
  const orgSlug = `org-m11-${runId}`;
  await navigateSpa(page, '/org');
  await expect(page.getByRole('heading', { name: 'Suas organizacoes' })).toBeVisible();
  await expect(page.getByText('Voce ainda nao participa de uma organizacao.')).toBeVisible();
  await page.locator('#org-name').fill(orgName);
  await page.locator('#org-slug').fill(orgSlug);
  const createOrgPromise = page.waitForResponse(
    (res) => res.url().endsWith('/api/organizations') && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Criar organizacao' }).click();
  const createOrgRes = await createOrgPromise;
  await assertStatus(createOrgRes, 201, 'Create disposable organization via OrgPicker UI');
  const organizationId = ((await createOrgRes.json()) as { id: string }).id;
  await expect(page.getByText('Organizacao criada.')).toBeVisible();

  await page.getByRole('button', { name: 'Abrir organizacao' }).click();
  await expect(page).toHaveURL(new RegExp(`/org/${organizationId}/vagas$`));

  // --- 1. Member invitations: create, revoke, real Mailpit email with token ONLY in #fragment ---
  await page.getByRole('link', { name: 'Convites' }).click();
  await expect(page).toHaveURL(new RegExp(`/org/${organizationId}/convites$`));
  await expect(page.getByText('O link de aceite e enviado por e-mail e nao e exibido nesta tela.')).toBeVisible();

  // Send and revoke a disposable invitation first.
  const revokedEmail = `revoked-${runId}@example.test`;
  await page.locator('#invite-email').fill(revokedEmail);
  const revokeInviteCreatePromise = page.waitForResponse(
    (res) => res.url().endsWith(`/api/organizations/${organizationId}/invitations`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Enviar convite' }).click();
  const revokeInviteCreateRes = await revokeInviteCreatePromise;
  await assertStatus(revokeInviteCreateRes, 201, 'Create invitation to be revoked');
  const revokeInviteBody = (await revokeInviteCreateRes.json()) as Record<string, unknown>;
  expect(revokeInviteBody['token']).toBeUndefined();
  expect(revokeInviteBody['tokenHash']).toBeUndefined();

  const revokedRow = page.locator('li', { hasText: revokedEmail });
  await expect(revokedRow).toContainText('Pending');
  const revokePromise = page.waitForResponse(
    (res) => res.url().includes(`/invitations/${String(revokeInviteBody['id'])}/revoke`) && res.request().method() === 'POST',
  );
  await revokedRow.getByRole('button', { name: 'Revogar' }).click();
  await assertStatus(await revokePromise, 200, 'Revoke pending invitation');
  await expect(page.getByText('Convite revogado.')).toBeVisible();
  await expect(revokedRow).toContainText('Revoked');

  // Send the invitation that will be accepted via the real Mailpit link.
  await page.locator('#invite-email').fill(invitedRecruiter.email);
  const acceptInviteCreatePromise = page.waitForResponse(
    (res) => res.url().endsWith(`/api/organizations/${organizationId}/invitations`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Enviar convite' }).click();
  const acceptInviteCreateRes = await acceptInviteCreatePromise;
  await assertStatus(acceptInviteCreateRes, 201, 'Create recruiter invitation');
  const acceptInviteBody = (await acceptInviteCreateRes.json()) as Record<string, unknown>;
  expect(acceptInviteBody['token']).toBeUndefined();
  await expect(page.locator('li', { hasText: invitedRecruiter.email })).toContainText('Pending');

  // Read the real Mailpit invitation email and verify #fragment-only token & no metadata leak.
  const inviteMailText = await waitForMailText(mailpit, invitedRecruiter.email, {
    bodyContains: '/accept-invitation#token=',
  });
  const { url: inviteUrl, token: inviteToken } = extractFragmentTokenUrl(inviteMailText, '/accept-invitation');
  expect(inviteMailText, 'Invitation email must not leak the organization name').not.toContain(orgName);
  expect(await page.content(), 'Admin invitations UI must never display the raw invitation token').not.toContain(
    inviteToken,
  );

  // Follow the ACTUAL emailed URL while unauthenticated; verify no redirect/query leak and hash wiped.
  const recruiterPage = await browser.newPage();
  let capturedRecruiterToken = '';
  await recruiterPage.goto(inviteUrl);
  await expect(recruiterPage.getByRole('heading', { name: 'Aceitar convite' })).toBeVisible();

  const currentUrlAfterLoad = await recruiterPage.evaluate(() => ({
    pathname: window.location.pathname,
    search: window.location.search,
    hash: window.location.hash,
  }));
  expect(currentUrlAfterLoad.pathname).toBe('/accept-invitation');
  expect(currentUrlAfterLoad.search, 'Token must never be copied into query string or ?retorno=').toBe('');
  expect(currentUrlAfterLoad.hash, 'AcceptInvitePage must clear #token from location.hash immediately').toBe('');

  await recruiterPage.locator('#invite-login-email').fill(invitedRecruiter.email);
  await recruiterPage.locator('#invite-login-password').fill(invitedRecruiter.password);
  const recruiterLoginPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith('/api/auth/login') && res.request().method() === 'POST',
  );
  const acceptCallPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith('/api/invitations/accept') && res.request().method() === 'POST',
  );
  await recruiterPage.getByRole('button', { name: 'Entrar' }).click();

  const recruiterLoginRes = await recruiterLoginPromise;
  await assertStatus(recruiterLoginRes, 200, 'Inline login on AcceptInvitePage');
  capturedRecruiterToken = ((await recruiterLoginRes.json()) as { tokens: { accessToken: string } }).tokens.accessToken;

  const acceptCallRes = await acceptCallPromise;
  await assertStatus(acceptCallRes, 200, 'Accept invitation via POST /api/invitations/accept');
  expect(acceptCallRes.request().url(), 'Accept endpoint URL must not include token or query string').not.toContain('?');
  expect(acceptCallRes.request().url()).not.toContain(inviteToken);
  expect(acceptCallRes.request().postDataJSON()).toEqual({ token: inviteToken });
  await expect(recruiterPage.getByText('Convite aceito. Voce ja pode acessar a organizacao.')).toBeVisible();

  // Single-use token replay must return uniform 404.
  const replayRes = await api.post('/api/invitations/accept', {
    headers: { Authorization: `Bearer ${capturedRecruiterToken}` },
    data: { token: inviteToken },
  });
  await assertStatus(replayRes, 404, 'Replaying a used invitation token');

  // Verify Recruiter membership works for analytics, while admin-only members route is denied (uniform 404).
  await navigateSpa(recruiterPage, '/org');
  await expect(recruiterPage.getByText(orgName)).toBeVisible();
  await expect(recruiterPage.getByText('Recruiter')).toBeVisible();
  await navigateSpa(recruiterPage, `/org/${organizationId}/analytics`);
  await expect(recruiterPage.getByRole('heading', { name: 'Analytics de recrutamento' })).toBeVisible();

  const recruiterAdminCheck = await api.get(`/api/organizations/${organizationId}/members`, {
    headers: { Authorization: `Bearer ${capturedRecruiterToken}`, 'X-Organization-Id': organizationId },
  });
  await assertStatus(recruiterAdminCheck, 404, 'Recruiter requesting admin-only members endpoint');

  // --- 2. Members management: last-admin protection (409) ---
  await page.getByRole('link', { name: 'Membros' }).click();
  await expect(page).toHaveURL(new RegExp(`/org/${organizationId}/membros$`));
  const adminMemberRow = page.locator('li', { hasText: orgAdmin.email });
  const recruiterMemberRow = page.locator('li', { hasText: invitedRecruiter.email });
  await expect(adminMemberRow).toContainText('OrganizationAdmin');
  await expect(recruiterMemberRow).toContainText('Recruiter');

  await adminMemberRow.getByRole('button', { name: 'Remover membro' }).click();
  const removeLastAdminPromise = page.waitForResponse(
    (res) => res.url().includes(`/api/organizations/${organizationId}/members/`) && res.request().method() === 'DELETE',
  );
  await adminMemberRow.getByRole('button', { name: 'Confirmar remocao' }).click();
  await assertStatus(await removeLastAdminPromise, 409, 'Attempt to remove last OrganizationAdmin');
  await expect(page.getByText('O ultimo administrador ativo nao pode ser removido.')).toBeVisible();

  // --- 3. Admin Analytics: k-anonymity (k=5), period switch, job funnel & stage times ---
  const { jobId } = await createPublishedJobApi(api, adminSession.accessToken, organizationId, `Vaga Analytics ${runId}`);

  await page.getByRole('link', { name: 'Analytics' }).click();
  await expect(page).toHaveURL(new RegExp(`/org/${organizationId}/analytics$`));
  await expect(page.getByRole('heading', { name: 'Analytics de recrutamento' })).toBeVisible();

  // With < 5 distinct candidates, overview metrics must show k-anonymity suppression message (never raw count/0).
  const overviewSection = page.locator('section[aria-labelledby="overview-title"]');
  await expect(overviewSection).toBeVisible();
  const overviewValues = await overviewSection.locator('dd').allTextContents();
  expect(overviewValues.length).toBe(3);
  for (const text of overviewValues) {
    expect(text.trim()).toBe('Dados insuficientes para exibir este recorte.');
  }

  // Switch period to 90d and verify real API calls.
  const overview90Promise = page.waitForResponse(
    (res) => res.url().includes(`/analytics/overview?period=90d`) && res.request().method() === 'GET',
  );
  const interviews90Promise = page.waitForResponse(
    (res) => res.url().includes(`/analytics/interviews?period=90d`) && res.request().method() === 'GET',
  );
  await page.locator('#period').selectOption('90d');
  await assertStatus(await overview90Promise, 200, 'Load 90d analytics overview');
  await assertStatus(await interviews90Promise, 200, 'Load 90d analytics interviews');

  // Select the published job and verify funnel & stage-times load with k=5 suppression.
  const funnelPromise = page.waitForResponse(
    (res) => res.url().includes(`/analytics/jobs/${jobId}/funnel?period=90d`) && res.request().method() === 'GET',
  );
  const stageTimesPromise = page.waitForResponse(
    (res) => res.url().includes(`/analytics/jobs/${jobId}/stage-times?period=90d`) && res.request().method() === 'GET',
  );
  await page.locator('#job').selectOption(jobId);
  await assertStatus(await funnelPromise, 200, 'Load job analytics funnel');
  await assertStatus(await stageTimesPromise, 200, 'Load job analytics stage times');

  const funnelSection = page.locator('section[aria-labelledby="funnel-title"]');
  await expect(funnelSection).toContainText('Candidaturas recebidas: Dados insuficientes para exibir este recorte.');
  await expect(funnelSection).toContainText('Assessment');
  await expect(funnelSection).toContainText('HR Interview');

  const stageTimesSection = page.locator('section[aria-labelledby="stage-times-title"]');
  await expect(stageTimesSection).toContainText('Dados insuficientes para exibir este recorte.');

  // API invariant: ranking/score query parameters are rejected with 400.
  const forbiddenQueryRes = await api.get(`/api/organizations/${organizationId}/analytics/overview`, {
    headers: { Authorization: `Bearer ${adminSession.accessToken}`, 'X-Organization-Id': organizationId },
    params: { period: '30d', minScore: '1' },
  });
  await assertStatus(forbiddenQueryRes, 400, 'Analytics rejects unsupported minScore parameter');

  // --- 4. Remove recruiter member and verify revoked access + organization audit log ---
  await page.getByRole('link', { name: 'Membros' }).click();
  await expect(recruiterMemberRow).toBeVisible();
  await recruiterMemberRow.getByRole('button', { name: 'Remover membro' }).click();
  const removeRecruiterPromise = page.waitForResponse(
    (res) => res.url().includes(`/api/organizations/${organizationId}/members/`) && res.request().method() === 'DELETE',
  );
  await recruiterMemberRow.getByRole('button', { name: 'Confirmar remocao' }).click();
  await assertStatus(await removeRecruiterPromise, 204, 'Remove disposable Recruiter member');
  await expect(page.getByText('Membro removido.')).toBeVisible();
  await expect(recruiterMemberRow).toHaveCount(0);

  // Removed member must receive uniform 404 on analytics.
  const removedAnalyticsRes = await api.get(`/api/organizations/${organizationId}/analytics/overview`, {
    headers: { Authorization: `Bearer ${capturedRecruiterToken}`, 'X-Organization-Id': organizationId },
    params: { period: '30d' },
  });
  await assertStatus(removedAnalyticsRes, 404, 'Removed member accessing organization analytics');

  // Audit log displays allowlisted org actions without IP or PII.
  const initialAuditPromise = page.waitForResponse(
    (res) => res.url().includes(`/api/organizations/${organizationId}/audit-events`) && res.request().method() === 'GET',
  );
  await page.getByRole('link', { name: 'Auditoria' }).click();
  await expect(page).toHaveURL(new RegExp(`/org/${organizationId}/auditoria$`));
  await expect(page.getByRole('heading', { name: 'Auditoria da organizacao' })).toBeVisible();
  await assertStatus(await initialAuditPromise, 200, 'Load initial organization audit events');

  const auditFrom = await offsetLocalDatetime(page, -60 * 24);
  const auditTo = await offsetLocalDatetime(page, 10);
  await page.locator('#audit-from').fill(auditFrom);
  await page.locator('#audit-to').fill(auditTo);
  const auditPromise = page.waitForResponse(
    (res) => res.url().includes(`/api/organizations/${organizationId}/audit-events`) && res.request().method() === 'GET',
  );
  await page.getByRole('button', { name: 'Consultar auditoria' }).click();
  const auditRes = await auditPromise;
  await assertStatus(auditRes, 200, 'Load organization audit events');
  const auditBody = (await auditRes.json()) as { items: Record<string, unknown>[] };
  const actions = auditBody.items.map((item) => String(item['action']));
  expect(actions).toContain('invitation.created');
  expect(actions).toContain('invitation.revoked');
  expect(actions).toContain('invitation.accepted');
  expect(actions).toContain('admin.member.deactivated');
  for (const item of auditBody.items) {
    expect(item['ip']).toBeUndefined();
    expect(item['ipAddress']).toBeUndefined();
    expect(JSON.stringify(item)).not.toContain(invitedRecruiter.email);
  }
  await expect(page.locator('table')).toContainText('invitation.accepted');

  await recruiterPage.close();
});
