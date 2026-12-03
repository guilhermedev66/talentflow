import { expect, request as playwrightRequest, test, type APIRequestContext } from '@playwright/test';
import { readFile } from 'node:fs/promises';
import {
  apiUrl,
  assertStatus,
  loginUi,
  mailpitUrl,
  navigateSpa,
  registerAndConfirmUsers,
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

test('candidate exercises LGPD data export and deletion request/cancellation with password re-auth', async ({
  page,
}) => {
  const [candidate] = await registerAndConfirmUsers(api, mailpit, [
    { prefix: 'lgpd-m11', displayName: 'Candidato LGPD' },
  ]);

  const session = await loginUi(page, candidate.email, candidate.password);
  const authHeaders = { Authorization: `Bearer ${session.accessToken}` };

  // Seed profile and disposable resume so the LGPD JSON export contains real candidate data.
  const profileRes = await api.put('/api/candidates/me/profile', {
    headers: authHeaders,
    data: {
      fullName: candidate.displayName,
      headline: 'Engenharia de Qualidade LGPD',
      summary: 'Dados descartaveis para validar exportacao e exclusao LGPD.',
      phone: null,
      city: 'Curitiba',
      state: 'PR',
      country: 'BR',
      visibility: 'Private',
    },
  });
  await assertStatus(profileRes, 201, 'Create candidate profile for LGPD export');

  const pdf = Buffer.from('%PDF-1.7\n1 0 obj\n<<>>\nendobj\n\n%%EOF\n', 'ascii');
  const resumeRes = await api.post('/api/candidates/me/resumes', {
    headers: authHeaders,
    multipart: {
      file: { name: 'curriculo-lgpd.pdf', mimeType: 'application/pdf', buffer: pdf },
    },
  });
  await assertStatus(resumeRes, 201, 'Upload disposable PDF resume for LGPD export');

  await navigateSpa(page, '/candidato/privacidade');
  await expect(page.getByRole('heading', { name: 'Meus dados e privacidade' })).toBeVisible();

  // --- 1. Wrong password on export -> 401 without logging out, password cleared ---
  await page.locator('#priv-password').fill('SenhaErrada!123456');
  const badExportPromise = page.waitForResponse(
    (res) => res.url().endsWith('/api/candidates/me/data-export') && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Exportar' }).click();
  await assertStatus(await badExportPromise, 401, 'LGPD export with wrong password');
  await expect(page.getByText('Senha incorreta.')).toBeVisible();
  await expect(page.locator('#priv-password')).toHaveValue('');
  await expect(page).toHaveURL(/\/candidato\/privacidade$/);

  // --- 2. Valid LGPD data export -> 200, JSON download verified, no storageKey leaked ---
  await page.locator('#priv-password').fill(candidate.password);
  const exportResponsePromise = page.waitForResponse(
    (res) => res.url().endsWith('/api/candidates/me/data-export') && res.request().method() === 'POST',
  );
  const downloadPromise = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Exportar' }).click();
  const [exportRes, download] = await Promise.all([exportResponsePromise, downloadPromise]);
  await assertStatus(exportRes, 200, 'LGPD export with valid password');
  await expect(page.getByText('Exportacao concluida.')).toBeVisible();
  await expect(page.locator('#priv-password')).toHaveValue('');
  expect(download.suggestedFilename()).toBe('meus-dados-talentflow.json');

  const downloadedPath = await download.path();
  expect(downloadedPath, 'Playwright must persist downloaded JSON file').toBeTruthy();
  const exportedJson = JSON.parse(await readFile(downloadedPath!, 'utf8')) as {
    profile: { fullName: string; headline: string; visibility: string } | null;
    resumes: Record<string, unknown>[];
    assessments: unknown[];
    interviews: unknown[];
  };
  expect(exportedJson.profile?.fullName).toBe(candidate.displayName);
  expect(exportedJson.profile?.visibility).toBe('Private');
  expect(exportedJson.resumes).toHaveLength(1);
  expect(exportedJson.resumes[0]['originalFileName']).toBe('curriculo-lgpd.pdf');
  expect(exportedJson.resumes[0]['storageKey'], 'Internal storageKey must never be exported').toBeUndefined();
  expect(Array.isArray(exportedJson.assessments)).toBe(true);
  expect(Array.isArray(exportedJson.interviews)).toBe(true);

  // --- 3. Wrong password on deletion request -> 401 without logging out, password cleared ---
  await page.locator('#priv-password').fill('OutraSenhaErrada!999');
  page.once('dialog', (dialog) => dialog.accept());
  const badDeletionPromise = page.waitForResponse(
    (res) => res.url().endsWith('/api/candidates/me/deletion-request') && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Pedir exclusao' }).click();
  await assertStatus(await badDeletionPromise, 401, 'LGPD deletion request with wrong password');
  await expect(page.getByText('Senha incorreta.')).toBeVisible();
  await expect(page.locator('#priv-password')).toHaveValue('');
  await expect(page).toHaveURL(/\/candidato\/privacidade$/);

  // --- 4. Valid LGPD deletion request (14-day grace period) + cancellation ---
  await page.locator('#priv-password').fill(candidate.password);
  page.once('dialog', (dialog) => dialog.accept());
  const createDeletionPromise = page.waitForResponse(
    (res) => res.url().endsWith('/api/candidates/me/deletion-request') && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Pedir exclusao' }).click();
  const createDeletionRes = await createDeletionPromise;
  await assertStatus(createDeletionRes, 201, 'LGPD deletion request with valid password');
  const deletionBody = (await createDeletionRes.json()) as {
    status: string;
    requestedAt: string;
    scheduledFor: string | null;
  };
  expect(deletionBody.status).toBe('Pending');
  expect(deletionBody.scheduledFor).toBeTruthy();
  const graceDays =
    (Date.parse(deletionBody.scheduledFor!) - Date.parse(deletionBody.requestedAt)) / (24 * 60 * 60 * 1000);
  expect(graceDays).toBeGreaterThanOrEqual(13.9);
  expect(graceDays).toBeLessThanOrEqual(14.1);

  await expect(page.locator('#priv-password')).toHaveValue('');
  await expect(page.getByText('Exclusao agendada para')).toBeVisible();
  const cancelBtn = page.getByRole('button', { name: 'Cancelar exclusao' });
  await expect(cancelBtn).toBeVisible();

  const cancelDeletionPromise = page.waitForResponse(
    (res) => res.url().endsWith('/api/candidates/me/deletion-request') && res.request().method() === 'DELETE',
  );
  await cancelBtn.click();
  await assertStatus(await cancelDeletionPromise, 204, 'Cancel pending LGPD deletion request');
  await expect(page.getByText('Pedido de exclusao cancelado.')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Pedir exclusao' })).toBeVisible();
});
