import { expect, request as playwrightRequest, test, type APIRequestContext } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import {
  apiUrl,
  assertStatus,
  createOrganizationApi,
  createProfileResumeAndApplyApi,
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

test('covers questionnaires, candidate assessments, anti-anchoring evaluations, and interview lifecycle', async ({
  browser,
  page,
}) => {
  const runId = randomUUID().replaceAll('-', '').slice(0, 10);
  const [orgAdmin, recruiter, candidate] = await registerAndConfirmUsers(api, mailpit, [
    { prefix: 'admin-ev', displayName: 'Admin Eval' },
    { prefix: 'rec-ev', displayName: 'Recrutador Eval' },
    { prefix: 'cand-ev', displayName: 'Candidato Eval' },
  ]);

  const adminSession = await loginUi(page, orgAdmin.email, orgAdmin.password);
  const org = await createOrganizationApi(api, adminSession.accessToken, `Org Eval ${runId}`, 'org-ev');
  const organizationId = org.id;
  const { jobId, stages } = await createPublishedJobApi(
    api,
    adminSession.accessToken,
    organizationId,
    `Vaga Eval ${runId}`,
  );
  const assessmentStage = stages.find((s) => s.kind === 'Assessment');
  const interviewStage = stages.find((s) => s.kind === 'Interview');
  expect(assessmentStage, 'Default job stages must include an Assessment stage').toBeTruthy();
  expect(interviewStage, 'Default job stages must include an Interview stage').toBeTruthy();

  // Invite recruiter through real API + Mailpit fragment token, then sign them in via UI.
  const inviteRes = await api.post(`/api/organizations/${organizationId}/invitations`, {
    headers: { Authorization: `Bearer ${adminSession.accessToken}`, 'X-Organization-Id': organizationId },
    data: { email: recruiter.email, role: 'Recruiter' },
  });
  await assertStatus(inviteRes, 201, 'Invite recruiter for evaluation and interview flow');
  const inviteMail = await waitForMailText(mailpit, recruiter.email, { bodyContains: '/accept-invitation#token=' });
  const { token: inviteToken } = extractFragmentTokenUrl(inviteMail, '/accept-invitation');

  const recruiterPage = await browser.newPage();
  const recruiterSession = await loginUi(recruiterPage, recruiter.email, recruiter.password);
  const acceptRes = await api.post('/api/invitations/accept', {
    headers: { Authorization: `Bearer ${recruiterSession.accessToken}` },
    data: { token: inviteToken },
  });
  await assertStatus(acceptRes, 200, 'Recruiter accepts invitation');

  // Sign candidate in via UI and prepare profile, resume and application via real API.
  const candidatePage = await browser.newPage();
  const candidateSession = await loginUi(candidatePage, candidate.email, candidate.password);
  const { applicationId } = await createProfileResumeAndApplyApi(
    api,
    candidateSession.accessToken,
    jobId,
    candidate.displayName,
  );

  // ============================================================================
  // PART A: Questionnaires, Candidate Assessment, Anti-Anchoring & Evaluations
  // ============================================================================
  const questionnaireTitle = `Avaliacao Tecnica ${runId}`;
  await navigateSpa(page, `/org/${organizationId}/questionarios`);
  await expect(page.getByRole('heading', { name: 'Questionarios de avaliacao' })).toBeVisible();
  await page.getByRole('button', { name: 'Novo questionario' }).click();

  await page.locator('#q-title').fill(questionnaireTitle);
  await page.locator('#q-limit').fill('45');
  await page.locator('#q-prompt-0').fill('Qual status HTTP confirma criacao de recurso?');
  const firstQuestionOptions = page.locator('fieldset.tf-rec-q').nth(0).getByPlaceholder('Opcao');
  await firstQuestionOptions.nth(0).fill('201 Created');
  await firstQuestionOptions.nth(1).fill('404 Not Found');

  await page.getByRole('button', { name: 'Adicionar questao' }).click();
  await page.locator('#q-kind-1').selectOption('ShortText');
  await page.locator('#q-prompt-1').fill('Descreva um principio de testes E2E.');

  const createQPromise = page.waitForResponse(
    (res) => res.url().endsWith(`/api/organizations/${organizationId}/questionnaires`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Criar', exact: true }).click();
  const createQRes = await createQPromise;
  await assertStatus(createQRes, 201, 'Create questionnaire in UI');
  const createdQ = (await createQRes.json()) as { id: string; version: { id: string } };
  const publishedVersionId = createdQ.version.id;

  const publishQPromise = page.waitForResponse(
    (res) => res.url().endsWith(`/versions/${publishedVersionId}/publish`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Publicar versao (Admin)' }).click();
  await assertStatus(await publishQPromise, 200, 'Publish questionnaire version in UI');
  await expect(page.locator('#q-editor-heading')).toContainText('(Published)');

  // Move application from stage 1 (Application) directly to stage 3 (Assessment) using FastTrack reason.
  await navigateSpa(page, `/org/${organizationId}/vagas/${jobId}/candidaturas/${applicationId}`);
  await expect(page.getByRole('heading', { name: 'Detalhe da candidatura' })).toBeVisible();
  await page.locator('#det-target-stage').selectOption(assessmentStage!.id);
  await page.getByLabel('Motivo de movimentacao').selectOption('FastTrack');
  const moveToAssessPromise = page.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/move`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Mover etapa' }).click();
  await assertStatus(await moveToAssessPromise, 200, 'Move application to Assessment stage');
  await expect(page.locator('section[aria-labelledby="app-core-heading"]')).toContainText(assessmentStage!.name);

  await expect(page.locator(`#assess-ver option[value="${publishedVersionId}"]`)).toHaveCount(1);
  await page.locator('#assess-ver').selectOption(publishedVersionId);
  await page.locator('#assess-due').fill('7');
  const assignPromise = page.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/assessments`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Atribuir questionario publicado' }).click();
  const assignRes = await assignPromise;
  await assertStatus(assignRes, 201, 'Assign published questionnaire to application');
  const assignmentId = ((await assignRes.json()) as { id: string }).id;
  await expect(page.locator('section[aria-labelledby="app-assess-heading"]')).toContainText(questionnaireTitle);

  // Candidate starts assessment, saves draft (If-Match), and submits (Idempotency-Key).
  await navigateSpa(candidatePage, '/candidato/avaliacoes');
  await expect(candidatePage.getByRole('heading', { name: 'Avaliacoes' })).toBeVisible();
  await candidatePage.getByRole('link', { name: questionnaireTitle }).click();
  await expect(candidatePage).toHaveURL(new RegExp(`/candidato/avaliacoes/${assignmentId}$`));

  const startBtn = candidatePage.getByRole('button', { name: 'Iniciar avaliacao' });
  await expect(startBtn).toBeDisabled();
  await candidatePage.getByLabel('Li o aviso e quero iniciar').check();
  await expect(startBtn).toBeEnabled();

  const startPromise = candidatePage.waitForResponse(
    (res) => res.url().endsWith(`/api/candidates/me/assessments/${assignmentId}/start`) && res.request().method() === 'POST',
  );
  await startBtn.click();
  await assertStatus(await startPromise, 200, 'Candidate starts assessment');
  await expect(candidatePage.getByRole('timer')).toBeVisible();

  await candidatePage.getByLabel('201 Created').check();
  await candidatePage.getByLabel('Descreva um principio de testes E2E.').fill('Execucao real sem mocks');

  const draftPromise = candidatePage.waitForResponse(
    (res) => res.url().endsWith(`/api/candidates/me/assessments/${assignmentId}/answers`) && res.request().method() === 'PUT',
  );
  await candidatePage.getByRole('button', { name: 'Salvar rascunho' }).click();
  const draftRes = await draftPromise;
  await assertStatus(draftRes, 200, 'Candidate saves assessment draft');
  expect(draftRes.request().headers()['if-match'], 'Saving draft must send If-Match header').toBeTruthy();
  await expect(candidatePage.getByText('Rascunho salvo.')).toBeVisible();

  const submitPromise = candidatePage.waitForResponse(
    (res) => res.url().endsWith(`/api/candidates/me/assessments/${assignmentId}/submit`) && res.request().method() === 'POST',
  );
  await candidatePage.getByRole('button', { name: 'Enviar respostas' }).click();
  const submitRes = await submitPromise;
  await assertStatus(submitRes, 200, 'Candidate submits assessment');
  expect(submitRes.request().headers()['idempotency-key'], 'Submitting assessment must send Idempotency-Key').toBeTruthy();
  await expect(candidatePage.getByText('Respostas enviadas em')).toBeVisible();

  // Admin submits a structured evaluation on the Assessment stage.
  const adminEvalComment = `Parecer independente do admin ${runId}`;
  const evalSectionAdmin = page.locator('section[aria-labelledby="app-eval-heading"]');
  await page.locator('#eval-stage').selectOption(assessmentStage!.id);
  await page.locator('#eval-rec').selectOption('StrongYes');
  await evalSectionAdmin.getByRole('button', { name: 'Adicionar criterio' }).click();
  await evalSectionAdmin.getByPlaceholder('Criterio').fill('Dominio tecnico');
  await evalSectionAdmin.getByLabel('Nota (1-5)').fill('5');
  await page.locator('#eval-comment').fill(adminEvalComment);
  const adminEvalPromise = page.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/evaluations`) && res.request().method() === 'POST',
  );
  await evalSectionAdmin.getByRole('button', { name: 'Registrar avaliacao' }).click();
  await assertStatus(await adminEvalPromise, 201, 'Admin submits structured evaluation');
  await expect(evalSectionAdmin).toContainText(adminEvalComment);

  // Recruiter opens application detail BEFORE submitting own evaluation -> anti-anchoring MUST hide both peer evaluation and assessment answers.
  await navigateSpa(recruiterPage, `/org/${organizationId}/vagas/${jobId}/candidaturas/${applicationId}`);
  await expect(recruiterPage.getByRole('heading', { name: 'Detalhe da candidatura' })).toBeVisible();

  const evalSectionRec = recruiterPage.locator('section[aria-labelledby="app-eval-heading"]');
  await expect(evalSectionRec).toContainText('Nenhuma avaliacao visivel.');
  await expect(evalSectionRec).not.toContainText(adminEvalComment);

  const assessSectionRec = recruiterPage.locator('section[aria-labelledby="app-assess-heading"]');
  const hiddenResultPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/assessments/${assignmentId}`) && res.request().method() === 'GET',
  );
  await assessSectionRec.getByRole('button', { name: 'Ver resultado' }).click();
  await assertStatus(await hiddenResultPromise, 200, 'Recruiter views assessment before own evaluation');
  await expect(assessSectionRec).toContainText(
    'Respostas ocultas por anti-ancoragem: envie sua avaliacao desta etapa para visualizar.',
  );
  await expect(assessSectionRec).not.toContainText('Execucao real sem mocks');

  // Recruiter submits own evaluation -> peer evaluation and assessment results/answers are revealed.
  const recruiterEvalComment = `Parecer independente do recrutador ${runId}`;
  await recruiterPage.locator('#eval-stage').selectOption(assessmentStage!.id);
  await recruiterPage.locator('#eval-rec').selectOption('Yes');
  await evalSectionRec.getByRole('button', { name: 'Adicionar criterio' }).click();
  await evalSectionRec.getByPlaceholder('Criterio').fill('Clareza');
  await evalSectionRec.getByLabel('Nota (1-5)').fill('4');
  await recruiterPage.locator('#eval-comment').fill(recruiterEvalComment);
  const recEvalPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/evaluations`) && res.request().method() === 'POST',
  );
  await evalSectionRec.getByRole('button', { name: 'Registrar avaliacao' }).click();
  await assertStatus(await recEvalPromise, 201, 'Recruiter submits own structured evaluation');

  await expect(evalSectionRec).toContainText(recruiterEvalComment);
  await expect(evalSectionRec).toContainText(adminEvalComment);
  await expect(evalSectionRec).toContainText('Forte sim 1 · Sim 1');

  const revealedResultPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/assessments/${assignmentId}`) && res.request().method() === 'GET',
  );
  await assessSectionRec.getByRole('button', { name: 'Ver resultado' }).click();
  await assertStatus(await revealedResultPromise, 200, 'Recruiter views revealed assessment result');
  await expect(assessSectionRec).toContainText('Pontuacao objetiva: 10 / 10');
  await expect(assessSectionRec).toContainText('Execucao real sem mocks');

  // ============================================================================
  // PART B: Interview Lifecycle (Schedule -> Confirm -> Reschedule -> Cancel, plus OnSite Decline)
  // ============================================================================
  // Move application to Interview stage first (required by backend domain rule).
  await page.locator('#det-target-stage').selectOption(interviewStage!.id);
  const moveToInterviewPromise = page.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/move`) && res.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Mover etapa' }).click();
  await assertStatus(await moveToInterviewPromise, 200, 'Move application to Interview stage');
  await expect(page.locator('section[aria-labelledby="app-core-heading"]')).toContainText(interviewStage!.name);

  // Recruiter schedules an Online interview via the /org/:orgId/entrevistas hub.
  await navigateSpa(recruiterPage, `/org/${organizationId}/entrevistas`);
  await expect(recruiterPage.getByRole('heading', { name: 'Entrevistas' })).toBeVisible();
  const appsListPromise = recruiterPage.waitForResponse(
    (res) => res.url().includes(`/jobs/${jobId}/applications`) && res.request().method() === 'GET',
  );
  await recruiterPage.locator('#iv-hub-job').selectOption(jobId);
  await assertStatus(await appsListPromise, 200, 'Load applications in recruiter interviews hub');
  await recruiterPage.locator('#iv-hub-app').selectOption(applicationId);

  const ivPanel = recruiterPage.locator('section[aria-labelledby="rec-interviews-heading"]');
  await expect(ivPanel).toBeVisible();
  await expect(recruiterPage.locator(`#iv-lead option[value="${recruiterSession.userId}"]`)).toHaveCount(1);

  const onlineStart = await offsetLocalDatetime(recruiterPage, 180);
  const onlineUrl = `https://meet.example.com/sala-${runId}`;
  await recruiterPage.locator('#iv-start').fill(onlineStart);
  await recruiterPage.locator('#iv-dur').fill('45');
  await recruiterPage.locator('#iv-mode').selectOption('Online');
  await recruiterPage.locator('#iv-url').fill(onlineUrl);
  await recruiterPage.locator('#iv-lead').selectOption(recruiterSession.userId);

  const scheduleOnlinePromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/interviews`) && res.request().method() === 'POST',
  );
  await ivPanel.getByRole('button', { name: 'Agendar entrevista' }).click();
  const scheduleOnlineRes = await scheduleOnlinePromise;
  await assertStatus(scheduleOnlineRes, 201, 'Schedule Online interview through hub UI');
  const onlineInterviewId = ((await scheduleOnlineRes.json()) as { id: string }).id;
  await expect(ivPanel).toContainText('Proposta');
  await expect(ivPanel).toContainText(onlineUrl);

  // Candidate sees and confirms the interview in /candidato/entrevistas.
  await navigateSpa(candidatePage, '/candidato/entrevistas');
  await expect(candidatePage.getByRole('heading', { name: 'Entrevistas' })).toBeVisible();
  await expect(candidatePage.getByText(onlineUrl)).toBeVisible();
  await expect(candidatePage.getByText('Aguardando sua confirmacao')).toBeVisible();

  const confirmIvPromise = candidatePage.waitForResponse(
    (res) =>
      res.url().endsWith(`/api/candidates/me/interviews/${onlineInterviewId}/confirm`) &&
      res.request().method() === 'POST',
  );
  await candidatePage.getByRole('button', { name: 'Confirmar presenca' }).click();
  const confirmIvRes = await confirmIvPromise;
  await assertStatus(confirmIvRes, 200, 'Candidate confirms interview');
  expect(confirmIvRes.request().headers()['if-match'], 'Confirming interview must send If-Match').toBeTruthy();
  await expect(candidatePage.getByText('Confirmada')).toBeVisible();

  // Recruiter reloads, reschedules (If-Match), and then cancels the Online interview (hiding meeting URL).
  const reloadIvPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/interviews`) && res.request().method() === 'GET',
  );
  await ivPanel.getByRole('button', { name: 'Recarregar dados' }).click();
  await assertStatus(await reloadIvPromise, 200, 'Reload interviews list');
  await expect(ivPanel).toContainText('Confirmada');

  const onlineRow = ivPanel.locator('li', { hasText: onlineUrl });
  const getIvPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/interviews/${onlineInterviewId}`) && res.request().method() === 'GET',
  );
  await onlineRow.getByRole('button', { name: 'Remarcar' }).click();
  await assertStatus(await getIvPromise, 200, 'Fetch interview ETag before rescheduling');

  const rescheduledStart = await offsetLocalDatetime(recruiterPage, 300);
  const rescheduledUrl = `https://meet.example.com/remarcada-${runId}`;
  await recruiterPage.locator('#iv-resched-start').fill(rescheduledStart);
  await recruiterPage.locator('#iv-resched-url').fill(rescheduledUrl);
  const reschedulePromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/interviews/${onlineInterviewId}/reschedule`) && res.request().method() === 'POST',
  );
  await ivPanel.getByRole('button', { name: 'Salvar' }).click();
  const rescheduleRes = await reschedulePromise;
  await assertStatus(rescheduleRes, 200, 'Reschedule interview with If-Match');
  expect(rescheduleRes.request().headers()['if-match'], 'Rescheduling must send If-Match').toBeTruthy();
  await expect(ivPanel).toContainText(rescheduledUrl);

  const rescheduledRow = ivPanel.locator('li', { hasText: rescheduledUrl });
  const cancelIvPromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/interviews/${onlineInterviewId}/cancel`) && res.request().method() === 'POST',
  );
  await rescheduledRow.getByRole('button', { name: 'Cancelar entrevista' }).click();
  const cancelIvRes = await cancelIvPromise;
  await assertStatus(cancelIvRes, 200, 'Cancel rescheduled interview');
  expect(cancelIvRes.request().headers()['if-match'], 'Cancelling must send If-Match').toBeTruthy();
  await expect(ivPanel).toContainText('Cancelada');
  await expect(ivPanel).not.toContainText(rescheduledUrl);

  // Recruiter schedules an OnSite interview; candidate declines it and application stays Active.
  const onSiteStart = await offsetLocalDatetime(recruiterPage, 420);
  const onSiteLocation = `Av. Paulista 1000 Sala ${runId}`;
  await recruiterPage.locator('#iv-start').fill(onSiteStart);
  await recruiterPage.locator('#iv-dur').fill('30');
  await recruiterPage.locator('#iv-mode').selectOption('OnSite');
  await recruiterPage.locator('#iv-loc').fill(onSiteLocation);
  await recruiterPage.locator('#iv-lead').selectOption(recruiterSession.userId);
  const scheduleOnSitePromise = recruiterPage.waitForResponse(
    (res) => res.url().endsWith(`/applications/${applicationId}/interviews`) && res.request().method() === 'POST',
  );
  await ivPanel.getByRole('button', { name: 'Agendar entrevista' }).click();
  const scheduleOnSiteRes = await scheduleOnSitePromise;
  await assertStatus(scheduleOnSiteRes, 201, 'Schedule OnSite interview');
  const onSiteInterviewId = ((await scheduleOnSiteRes.json()) as { id: string }).id;
  await expect(ivPanel).toContainText(onSiteLocation);

  // Navigate away and back inside candidate shell so InterviewsPage fetches fresh list.
  await candidatePage.getByRole('link', { name: 'Candidaturas' }).click();
  await candidatePage.getByRole('link', { name: 'Entrevistas' }).click();
  const onSiteCandidateRow = candidatePage.locator('li', { hasText: onSiteLocation });
  await expect(onSiteCandidateRow).toBeVisible();

  candidatePage.once('dialog', (dialog) => dialog.accept());
  const declinePromise = candidatePage.waitForResponse(
    (res) =>
      res.url().endsWith(`/api/candidates/me/interviews/${onSiteInterviewId}/decline`) &&
      res.request().method() === 'POST',
  );
  await onSiteCandidateRow.getByRole('button', { name: 'Recusar' }).click();
  await assertStatus(await declinePromise, 200, 'Candidate declines OnSite interview');
  await expect(candidatePage.getByText('Recusada')).toBeVisible();

  // Domain invariant: declining an interview never rejects or closes the application.
  const appAfterDecline = await api.get(`/api/candidates/me/applications/${applicationId}`, {
    headers: { Authorization: `Bearer ${candidateSession.accessToken}` },
  });
  await assertStatus(appAfterDecline, 200, 'Read candidate application after declining interview');
  const appState = (await appAfterDecline.json()) as { status: string };
  expect(appState.status).toBe('Active');

  await recruiterPage.close();
  await candidatePage.close();
});
