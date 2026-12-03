import { expect, type APIRequestContext, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';

export const apiUrl = process.env.E2E_API_URL ?? 'http://127.0.0.1:5026';
export const mailpitUrl = process.env.E2E_MAILPIT_URL ?? 'http://127.0.0.1:8025';
export const webUrl = process.env.E2E_WEB_URL ?? 'http://localhost:4200';

export interface DisposableUser {
  email: string;
  password: string;
  displayName: string;
}

export interface LoggedInSession {
  accessToken: string;
  userId: string;
  email: string;
  displayName: string;
}

export interface JobStageInfo {
  id: string;
  name: string;
  order: number;
  kind: string;
}

export async function assertStatus(
  response: { status(): number; text?(): Promise<string> },
  expected: number,
  action: string,
): Promise<void> {
  if (response.status() !== expected) {
    const body = response.text ? await response.text().catch(() => '') : '';
    expect(response.status(), `${action} returned HTTP ${response.status()}: ${body.slice(0, 400)}`).toBe(expected);
  }
}

/** Navigate through Angular's popstate route without reloading away the in-memory JWT. */
export async function navigateSpa(page: Page, path: string): Promise<void> {
  await page.evaluate((target) => {
    window.history.pushState(null, '', target);
    window.dispatchEvent(new PopStateEvent('popstate', { state: null }));
  }, path);
  const escaped = path.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  await expect(page).toHaveURL(new RegExp(`${escaped}(?:\\?.*)?$`));
}

/** Signs in through the Angular login UI and captures the JWT from the real API response (no extra /login call). */
export async function loginUi(page: Page, email: string, password: string): Promise<LoggedInSession> {
  await page.goto('/entrar');
  await page.locator('#email').fill(email);
  await page.locator('#password').fill(password);
  const loginPromise = page.waitForResponse(
    (response) => response.url().endsWith('/api/auth/login') && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Entrar' }).click();
  const loginResponse = await loginPromise;
  await assertStatus(loginResponse, 200, `Login through Angular UI for ${email}`);
  const body = (await loginResponse.json()) as {
    tokens: { accessToken: string };
    user: { id: string; email: string; displayName: string };
  };
  await expect(page).toHaveURL(/\/vagas(?:\?.*)?$/);
  return {
    accessToken: body.tokens.accessToken,
    userId: body.user.id,
    email: body.user.email,
    displayName: body.user.displayName,
  };
}

export async function waitForMailText(
  mailpit: APIRequestContext,
  email: string,
  options: { bodyContains?: string; timeoutMs?: number } = {},
): Promise<string> {
  const deadline = Date.now() + (options.timeoutMs ?? 75_000);
  const needle = options.bodyContains?.toLowerCase() ?? '';
  while (Date.now() < deadline) {
    const result = await mailpit.get('/api/v1/search', { params: { query: `to:${email}`, limit: '20' } });
    if (result.ok()) {
      const body = (await result.json()) as {
        messages?: Record<string, unknown>[];
        Messages?: Record<string, unknown>[];
      };
      const messages = body.messages ?? body.Messages ?? [];
      for (const message of messages) {
        if (!JSON.stringify(message).toLowerCase().includes(email.toLowerCase())) continue;
        const idValue = message['ID'] ?? message['id'];
        if (typeof idValue !== 'string') continue;
        const textResponse = await mailpit.get(`/view/${encodeURIComponent(idValue)}.txt`);
        if (!textResponse.ok()) continue;
        const text = await textResponse.text();
        if (!needle || text.toLowerCase().includes(needle)) {
          return text;
        }
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 1_000));
  }
  throw new Error(
    `No Mailpit message arrived for ${email}${options.bodyContains ? ` containing "${options.bodyContains}"` : ''}`,
  );
}

/** Extracts an emailed URL and verifies the token is strictly inside #fragment (never in query string). */
export function extractFragmentTokenUrl(emailText: string, expectedPath: string): { url: string; token: string } {
  const escapedPath = expectedPath.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = emailText.match(new RegExp(`(https?://[^\\s]+${escapedPath}[^\\s]*)`));
  expect(match, `Email must contain a link to ${expectedPath}`).not.toBeNull();
  const rawUrl = match![1];
  const parsed = new URL(rawUrl);
  expect(parsed.pathname, `Email link pathname must be ${expectedPath}`).toBe(expectedPath);
  expect(parsed.search, `Email link for ${expectedPath} must not carry query parameters`).toBe('');
  const fragmentParams = new URLSearchParams(parsed.hash.replace(/^#/, ''));
  const token = fragmentParams.get('token') ?? '';
  expect(token, `Email link for ${expectedPath} must carry token in #fragment`).toMatch(/^[A-Za-z0-9_-]{20,128}$/);
  return { url: rawUrl, token };
}

/**
 * Registers disposable users together so the 10s EmailOutboxService tick dispatches all confirmation e-mails in one cycle,
 * then confirms every account using the real Mailpit fragment tokens.
 */
export async function registerAndConfirmUsers(
  api: APIRequestContext,
  mailpit: APIRequestContext,
  specs: { prefix: string; displayName: string }[],
): Promise<DisposableUser[]> {
  const users: DisposableUser[] = specs.map((spec) => {
    const id = randomUUID().replaceAll('-', '').slice(0, 14);
    return {
      email: `${spec.prefix}-${id}@example.test`,
      password: `E2e!${randomUUID().replaceAll('-', '').slice(0, 20)}`,
      displayName: `${spec.displayName} ${id.slice(0, 6)}`,
    };
  });

  for (const user of users) {
    const res = await api.post('/api/auth/register', {
      data: { email: user.email, password: user.password, displayName: user.displayName },
    });
    await assertStatus(res, 201, `Register disposable account ${user.email}`);
  }

  for (const user of users) {
    const text = await waitForMailText(mailpit, user.email, { bodyContains: '/confirm-email#token=' });
    const { token } = extractFragmentTokenUrl(text, '/confirm-email');
    const confirmRes = await api.post('/api/auth/confirm-email', { data: { token } });
    await assertStatus(confirmRes, 200, `Confirm disposable account ${user.email}`);
  }

  return users;
}

export async function createOrganizationApi(
  api: APIRequestContext,
  accessToken: string,
  name: string,
  slugPrefix: string,
): Promise<{ id: string; name: string; slug: string }> {
  const slug = `${slugPrefix}-${randomUUID().replaceAll('-', '').slice(0, 16)}`;
  const res = await api.post('/api/organizations', {
    headers: { Authorization: `Bearer ${accessToken}` },
    data: { name, slug },
  });
  await assertStatus(res, 201, `Create disposable organization ${name}`);
  return (await res.json()) as { id: string; name: string; slug: string };
}

export async function createPublishedJobApi(
  api: APIRequestContext,
  accessToken: string,
  orgId: string,
  title: string,
): Promise<{ jobId: string; stages: JobStageInfo[] }> {
  const orgHeaders = { Authorization: `Bearer ${accessToken}`, 'X-Organization-Id': orgId };
  const createRes = await api.post(`/api/organizations/${orgId}/jobs`, {
    headers: orgHeaders,
    data: {
      title,
      description: 'Vaga descartavel criada pela suite E2E M11.',
      location: 'Remoto - Brasil',
      workMode: 'Remote',
      employmentType: 'FullTime',
      seniority: 'Mid',
      showSalary: false,
    },
  });
  await assertStatus(createRes, 201, `Create draft job ${title}`);
  const job = (await createRes.json()) as { id: string };
  let etag = createRes.headers()['etag'];
  expect(etag, 'Create job response must include ETag').toBeTruthy();

  const reqRes = await api.post(`/api/organizations/${orgId}/jobs/${job.id}/requirements`, {
    headers: { ...orgHeaders, 'If-Match': etag },
    data: { kind: 'Skill', text: 'Experiencia em testes automatizados', isRequired: true, minYears: null },
  });
  await assertStatus(reqRes, 201, `Add requirement to job ${title}`);
  etag = reqRes.headers()['etag'] ?? etag;

  const publishRes = await api.post(`/api/organizations/${orgId}/jobs/${job.id}/publish`, {
    headers: { ...orgHeaders, 'If-Match': etag },
    data: { reason: null },
  });
  await assertStatus(publishRes, 200, `Publish job ${title}`);

  const stagesRes = await api.get(`/api/organizations/${orgId}/jobs/${job.id}/stages`, { headers: orgHeaders });
  await assertStatus(stagesRes, 200, `Read stages for job ${title}`);
  const stages = (await stagesRes.json()) as JobStageInfo[];
  return { jobId: job.id, stages };
}

export async function createProfileResumeAndApplyApi(
  api: APIRequestContext,
  accessToken: string,
  jobId: string,
  fullName: string,
): Promise<{ applicationId: string }> {
  const authHeaders = { Authorization: `Bearer ${accessToken}` };
  const profileRes = await api.put('/api/candidates/me/profile', {
    headers: authHeaders,
    data: {
      fullName,
      headline: 'Candidato E2E',
      summary: 'Resumo descartavel para validacao E2E.',
      phone: null,
      city: 'Sao Paulo',
      state: 'SP',
      country: 'BR',
      visibility: 'VisibleToApplied',
    },
  });
  await assertStatus(profileRes, 201, `Create candidate profile for ${fullName}`);

  const pdf = Buffer.from('%PDF-1.7\n1 0 obj\n<<>>\nendobj\n\n%%EOF\n', 'ascii');
  const resumeRes = await api.post('/api/candidates/me/resumes', {
    headers: authHeaders,
    multipart: {
      file: { name: 'curriculo-e2e.pdf', mimeType: 'application/pdf', buffer: pdf },
    },
  });
  await assertStatus(resumeRes, 201, `Upload PDF resume for ${fullName}`);

  const applyRes = await api.post(`/api/jobs/${jobId}/applications`, {
    headers: { ...authHeaders, 'Idempotency-Key': randomUUID() },
    data: { coverLetter: 'Candidatura descartavel E2E.', shareContact: true, shareProfileDetails: true },
  });
  await assertStatus(applyRes, 201, `Apply to job ${jobId}`);
  const app = (await applyRes.json()) as { id: string };
  return { applicationId: app.id };
}

/** Computes a YYYY-MM-DDTHH:mm value in the browser's own local timezone so datetime-local inputs always match. */
export async function offsetLocalDatetime(page: Page, offsetMinutes: number): Promise<string> {
  return page.evaluate((deltaMinutes) => {
    const d = new Date(Date.now() + deltaMinutes * 60_000);
    const pad = (n: number) => String(n).padStart(2, '0');
    return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
  }, offsetMinutes);
}
