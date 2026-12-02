import { expect, request as playwrightRequest, test, type APIRequestContext, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';

const apiUrl = process.env.E2E_API_URL ?? 'http://127.0.0.1:5026';
const mailpitUrl = process.env.E2E_MAILPIT_URL ?? 'http://127.0.0.1:8025';
const adminEmail = required('E2E_ADMIN_EMAIL');
const adminPassword = required('E2E_ADMIN_PASSWORD');

let api: APIRequestContext;
let mailpit: APIRequestContext;
let adminToken = '';
let organizationId = '';
let jobId = '';

function required(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`Missing required E2E environment variable: ${name}`);
  return value;
}

async function assertStatus(response: { status(): number }, expected: number, action: string): Promise<void> {
  expect(response.status(), `${action} returned HTTP ${response.status()}`).toBe(expected);
}

async function login(page: Page, email: string, password: string): Promise<void> {
  await page.goto('/entrar');
  await page.locator('#email').fill(email);
  await page.locator('#password').fill(password);
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page).toHaveURL(/\/vagas(?:\?.*)?$/);
}

/** Navigate through Angular's popstate route without reloading away the in-memory JWT. */
async function navigateSpa(page: Page, path: string): Promise<void> {
  await page.evaluate(target => {
    window.history.pushState(null, '', target);
    window.dispatchEvent(new PopStateEvent('popstate', { state: null }));
  }, path);
  await expect(page).toHaveURL(new RegExp(`${path.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}$`));
}

async function waitForConfirmationText(email: string): Promise<string> {
  const deadline = Date.now() + 75_000;
  while (Date.now() < deadline) {
    const result = await mailpit.get('/api/v1/search', { params: { query: `to:${email}`, limit: '10' } });
    if (result.ok()) {
      const body = await result.json() as { messages?: Record<string, unknown>[]; Messages?: Record<string, unknown>[] };
      const messages = body.messages ?? body.Messages ?? [];
      const message = messages.find(item => JSON.stringify(item).toLowerCase().includes(email.toLowerCase()));
      const idValue = message?.['ID'] ?? message?.['id'];
      if (typeof idValue === 'string') {
        const text = await mailpit.get(`/view/${encodeURIComponent(idValue)}.txt`);
        if (text.ok()) return text.text();
      }
    }
    await new Promise(resolve => setTimeout(resolve, 1_000));
  }
  throw new Error(`No confirmation email arrived in Mailpit for generated E2E recipient ${email}`);
}

async function createAndPublishJob(page: Page): Promise<string> {
  const title = `E2E Recruiter ${randomUUID().slice(0, 8)}`;
  await navigateSpa(page, '/org');
  await expect(page.getByRole('heading', { name: 'Suas organizacoes' })).toBeVisible();
  await page.getByRole('button', { name: 'Abrir organizacao' }).click();
  await expect(page).toHaveURL(new RegExp(`/org/${organizationId}/vagas$`));
  await page.getByRole('button', { name: 'Nova vaga' }).click();
  await page.locator('#job-title').fill(title);
  await page.locator('#job-desc').fill('Vaga descartavel criada pela suite E2E.');
  await page.locator('#job-location').fill('Remoto - Brasil');
  const createResponsePromise = page.waitForResponse(response =>
    response.url().includes(`/api/organizations/${organizationId}/jobs`) && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Salvar' }).click();
  const createResponse = await createResponsePromise;
  await assertStatus(createResponse, 201, 'Create job in recruiter UI');
  const job = await createResponse.json() as { id: string };

  await page.locator('#req-text').fill('Experiencia em testes E2E');
  const requirementResponsePromise = page.waitForResponse(response =>
    response.url().includes(`/api/organizations/${organizationId}/jobs/${job.id}/requirements`) && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Adicionar requisito' }).click();
  const requirementResponse = await requirementResponsePromise;
  await assertStatus(requirementResponse, 201, 'Add publication requirement in recruiter UI');

  const publishResponsePromise = page.waitForResponse(response => response.url().endsWith(`/jobs/${job.id}/publish`));
  await page.getByRole('button', { name: 'Publicar' }).click();
  const publishResponse = await publishResponsePromise;
  await assertStatus(publishResponse, 200, 'Publish job in recruiter UI');
  await expect(page.getByText(title)).toBeVisible();
  return job.id;
}

test.beforeAll(async () => {
  api = await playwrightRequest.newContext({ baseURL: apiUrl });
  mailpit = await playwrightRequest.newContext({ baseURL: mailpitUrl });
  const loginResponse = await api.post('/api/auth/login', { data: { email: adminEmail, password: adminPassword } });
  await assertStatus(loginResponse, 200, 'Sign in E2E organization administrator for API setup');
  const loginBody = await loginResponse.json() as { tokens: { accessToken: string } };
  adminToken = loginBody.tokens.accessToken;
  const createdOrganization = await api.post('/api/organizations', {
    headers: { Authorization: `Bearer ${adminToken}` },
    data: { name: 'TalentFlow E2E', slug: `e2e-${randomUUID().replaceAll('-', '').slice(0, 20)}` },
  });
  await assertStatus(createdOrganization, 201, 'Create disposable organization through API setup');
  organizationId = (await createdOrganization.json() as { id: string }).id;
  const memberships = await api.get('/api/organizations', { headers: { Authorization: `Bearer ${adminToken}` } });
  await assertStatus(memberships, 200, 'Read E2E administrator organization membership through API setup');
  const memberOrganization = (await memberships.json() as { id: string; role: string }[])
    .find(item => item.id === organizationId);
  expect(memberOrganization?.role, 'created organization grants the seeded account OrganizationAdmin membership')
    .toBe('OrganizationAdmin');
});

test.afterAll(async () => {
  await api?.dispose();
  await mailpit?.dispose();
});

test('protected route redirects, anonymous API returns uniform 404s, and login is labelled', async ({ browser }) => {
  const page = await browser.newPage();
  await page.goto('/candidato/perfil');
  await expect(page).toHaveURL(/\/entrar\?/);
  await expect(page.getByRole('main')).toBeVisible();
  await expect(page.getByLabel('E-mail')).toBeVisible();
  await expect(page.getByLabel('Senha')).toBeVisible();

  const anonymousApi = await playwrightRequest.newContext({ baseURL: apiUrl });
  const protectedResponse = await anonymousApi.get('/api/candidates/me/profile');
  await assertStatus(protectedResponse, 401, 'Anonymous candidate profile request');
  const malformedId = await anonymousApi.get('/api/jobs/not-a-guid');
  const missingId = await anonymousApi.get(`/api/jobs/${randomUUID()}`);
  await assertStatus(malformedId, 404, 'Malformed public job id');
  await assertStatus(missingId, 404, 'Unknown public job id');
  const malformedProblem = await malformedId.json() as Record<string, unknown>;
  const missingProblem = await missingId.json() as Record<string, unknown>;
  expect({ status: malformedProblem['status'], title: malformedProblem['title'], type: malformedProblem['type'] })
    .toEqual({ status: missingProblem['status'], title: missingProblem['title'], type: missingProblem['type'] });
  await anonymousApi.dispose();
  await page.close();
});

test('registers, receives confirmation email, creates a profile, applies, and moves the application on the Kanban', async ({ browser, page }) => {
  const runId = randomUUID().replaceAll('-', '').slice(0, 14);
  const candidateEmail = `candidate-${runId}@example.test`;
  const candidatePassword = randomUUID().replaceAll('-', '').slice(0, 24);
  await login(page, adminEmail, adminPassword);
  jobId = await createAndPublishJob(page);
  const publishedJob = await api.get(`/api/jobs/${jobId}`);
  await assertStatus(publishedJob, 200, 'Read publicly published job from real API');

  const candidate = await browser.newPage();
  await candidate.goto('/cadastro');
  await candidate.locator('#name').fill(`Candidato E2E ${runId}`);
  await candidate.locator('#email').fill(candidateEmail);
  await candidate.locator('#password').fill(candidatePassword);
  const registrationPromise = candidate.waitForResponse(response => response.url().endsWith('/api/auth/register'));
  await candidate.getByRole('button', { name: 'Criar conta' }).click();
  const registration = await registrationPromise;
  await assertStatus(registration, 201, 'Register candidate through Angular UI');

  const emailText = await waitForConfirmationText(candidateEmail);
  const linkMatch = emailText.match(/https?:\/\/localhost:4200\/confirm-email#token=([A-Za-z0-9_-]{20,128})/);
  expect(linkMatch, 'Mailpit confirmation message contains the configured fragment token').not.toBeNull();
  const confirmationToken = linkMatch![1];
  const emailConfirmationUrl = `http://localhost:4200/confirm-email#token=${confirmationToken}`;
  // Follow the actual e-mail link first. Its /confirm-email path currently has no Angular route;
  // use the existing /confirmar-email page only to continue exercising the remaining real flows.
  await candidate.goto(emailConfirmationUrl);
  const emailPathReachedFrontend = await candidate.getByRole('heading', { name: 'Confirmacao de e-mail' }).isVisible().catch(() => false);
  if (!emailPathReachedFrontend) {
    const stillUnconfirmed = await api.post('/api/auth/login', { data: { email: candidateEmail, password: candidatePassword } });
    await assertStatus(stillUnconfirmed, 401, 'Login remains unavailable after following the emailed frontend path');
    await candidate.goto(`/confirmar-email#token=${confirmationToken}`);
  }
  await expect(candidate.getByText('E-mail confirmado. Voce ja pode entrar.')).toBeVisible();
  await login(candidate, candidateEmail, candidatePassword);

  await navigateSpa(candidate, '/candidato/perfil');
  await expect(candidate.locator('#p-fullName')).toBeVisible();
  await candidate.locator('#p-fullName').fill(`Candidato E2E ${runId}`);
  await candidate.locator('#p-headline').fill('Teste de recrutamento');
  await candidate.locator('#p-visibility').selectOption('VisibleToApplied');
  const profileSave = candidate.waitForResponse(response => response.url().endsWith('/api/candidates/me/profile') && response.request().method() === 'PUT');
  await candidate.getByRole('button', { name: 'Salvar' }).click();
  await assertStatus(await profileSave, 201, 'Create candidate profile through Angular UI');
  await expect(candidate.getByText('Perfil salvo.')).toBeVisible();

  const pdf = Buffer.from('%PDF-1.7\n1 0 obj\n<<>>\nendobj\n\n%%EOF\n', 'ascii');
  const resumeResponsePromise = candidate.waitForResponse(response => response.url().endsWith('/api/candidates/me/resumes') && response.request().method() === 'POST');
  await candidate.locator('#resume-file').setInputFiles({ name: 'resume-e2e.pdf', mimeType: 'application/pdf', buffer: pdf });
  await assertStatus(await resumeResponsePromise, 201, 'Upload disposable PDF resume through Angular UI');

  await navigateSpa(candidate, `/vagas/${jobId}`);
  await expect(candidate.getByRole('heading', { level: 1 })).toContainText('E2E Recruiter');
  const applicationPromise = candidate.waitForResponse(response => response.url().endsWith(`/api/jobs/${jobId}/applications`) && response.request().method() === 'POST');
  await candidate.getByRole('button', { name: 'Enviar candidatura' }).click();
  const applicationResponse = await applicationPromise;
  await assertStatus(applicationResponse, 201, 'Apply to published job through Angular UI');
  const applicationId = (await applicationResponse.json() as { id: string }).id;
  await expect(candidate.getByText('Candidatura enviada.')).toBeVisible();

  const stagesResponse = await api.get(`/api/organizations/${organizationId}/jobs/${jobId}/stages`, {
    headers: { Authorization: `Bearer ${adminToken}`, 'X-Organization-Id': organizationId },
  });
  await assertStatus(stagesResponse, 200, 'Read stages for Kanban movement');
  const stages = await stagesResponse.json() as { id: string; name: string; order: number; kind: string }[];
  const nextStage = stages.find(stage => stage.order === 2);
  expect(nextStage).toBeTruthy();

  await navigateSpa(page, `/org/${organizationId}/vagas/${jobId}/pipeline`);
  await expect(page.getByRole('heading', { name: 'Pipeline da vaga (Kanban)' })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Colunas do pipeline' })).toContainText(`Candidato E2E ${runId}`);
  await page.getByRole('button', { name: 'Acoes' }).first().click();
  await page.getByRole('button', { name: 'Mover etapa' }).click();
  await page.locator('#pl-target-stage').selectOption(nextStage!.id);
  const movement = page.waitForResponse(response => response.url().endsWith(`/applications/${applicationId}/move`));
  await page.getByRole('button', { name: 'Confirmar acao' }).click();
  await assertStatus(await movement, 200, 'Move application from recruiter Kanban UI');
  await expect(page.getByRole('region', { name: 'Colunas do pipeline' })).toContainText(nextStage!.name);

  // Keep this assertion strict: it remains red until the actual e-mail link resolves to the UI.
  expect(emailPathReachedFrontend, 'email confirmation link must resolve to the Angular confirmation page').toBe(true);
  await candidate.close();
});
