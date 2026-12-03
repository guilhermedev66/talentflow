import { AbstractControl, ValidationErrors } from '@angular/forms';
import {
  ApplicationStatus,
  EmploymentType,
  InterviewMode,
  InterviewStatus,
  JobStatus,
  MoveReasonCode,
  QuestionKind,
  Recommendation,
  RejectionReasonCode,
  ReopenReasonCode,
  RequirementKind,
  SeniorityLevel,
  StageKind,
  WorkMode,
} from '../../api/recruiter-models';

/** Valida URL HTTPS de reuniao alinhada a MeetingUrlRules (https, sem barra invertida, sem '@' na autoridade, ASCII imprimivel). */
export function httpsMeetingUrlValidator(control: AbstractControl<string>): ValidationErrors | null {
  const raw = control.value?.trim();
  if (!raw) return null;
  if (raw.length > 500) return { meetingUrl: true };
  if (/[\s\\]/.test(raw)) return { meetingUrl: true };
  for (let i = 0; i < raw.length; i++) {
    const code = raw.charCodeAt(i);
    if (code <= 0x1f || code >= 0x7f) return { meetingUrl: true };
  }
  if (!raw.toLowerCase().startsWith('https://')) return { meetingUrl: true };
  const afterScheme = raw.slice('https://'.length);
  const slashIdx = afterScheme.search(/[/?#]/);
  const authority = slashIdx >= 0 ? afterScheme.slice(0, slashIdx) : afterScheme;
  if (!authority || authority.includes('@')) return { meetingUrl: true };
  try {
    const uri = new URL(raw);
    if (uri.protocol !== 'https:' || !uri.hostname.includes('.') || uri.port) return { meetingUrl: true };
  } catch {
    return { meetingUrl: true };
  }
  return null;
}

function hasRawAuthorityCredentials(trimmed: string): boolean {
  const schemeEnd = trimmed.indexOf('://');
  if (schemeEnd < 0) return true;
  const rest = trimmed.slice(schemeEnd + 3);
  const slashIdx = rest.search(/[/?#]/);
  const authority = slashIdx >= 0 ? rest.slice(0, slashIdx) : rest;
  return !authority || authority.includes('@');
}

/** Garante links externos seguros (somente http/https, sem credenciais nem barra invertida) antes de renderizar href. */
export function safeHttpUrl(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const trimmed = raw.trim();
  if (!trimmed || trimmed.includes('\\') || hasRawAuthorityCredentials(trimmed)) return null;
  try {
    const uri = new URL(trimmed);
    if (uri.username || uri.password) return null;
    return uri.protocol === 'https:' || uri.protocol === 'http:' ? uri.toString() : null;
  } catch {
    return null;
  }
}

/** Garante link HTTPS seguro (exigido para meetingUrl: somente https, sem credenciais nem barra invertida). */
export function safeHttpsUrl(raw: string | null | undefined): string | null {
  const safe = safeHttpUrl(raw);
  if (!safe) return null;
  try {
    const uri = new URL(safe);
    return uri.protocol === 'https:' ? uri.toString() : null;
  } catch {
    return null;
  }
}

/** Valida faixa salarial no formulario de vaga (salaryMax >= salaryMin e moeda de 3 letras quando salario informado). */
export function salaryRangeValidator(group: AbstractControl): ValidationErrors | null {
  const minVal = group.get('salaryMin')?.value as string | number | null;
  const maxVal = group.get('salaryMax')?.value as string | number | null;
  const currency = String(group.get('currency')?.value ?? '').trim();
  const min = minVal === '' || minVal === null || minVal === undefined ? null : Number(minVal);
  const max = maxVal === '' || maxVal === null || maxVal === undefined ? null : Number(maxVal);

  if (min !== null && (!Number.isFinite(min) || min < 0)) return { salaryRange: true };
  if (max !== null && (!Number.isFinite(max) || max < 0)) return { salaryRange: true };
  if (min !== null && max !== null && max < min) return { salaryRange: true };
  if ((min !== null || max !== null) && !/^[A-Za-z]{3}$/.test(currency)) return { salaryRange: true };
  return null;
}

/**
 * Converte valor de `<input type="datetime-local">` (`YYYY-MM-DDTHH:mm`) para ISO-8601 com offset explicito
 * (`Z` ou `±HH:MM`), obrigatorio no backend (InterviewsController).
 */
export function localDatetimeToIsoWithOffset(localValue: string, tzOffsetMinutes?: number): string | null {
  const trimmed = localValue.trim();
  const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2}))?$/.exec(trimmed);
  if (!match) return null;
  const [, y, mo, d, h, mi, sec] = match;
  const date = new Date(Number(y), Number(mo) - 1, Number(d), Number(h), Number(mi), Number(sec ?? '0'));
  if (Number.isNaN(date.getTime())) return null;
  const offset = tzOffsetMinutes ?? date.getTimezoneOffset();
  if (offset === 0) return `${y}-${mo}-${d}T${h}:${mi}:${sec ?? '00'}Z`;
  const sign = offset > 0 ? '-' : '+';
  const abs = Math.abs(offset);
  const oh = String(Math.floor(abs / 60)).padStart(2, '0');
  const om = String(abs % 60).padStart(2, '0');
  return `${y}-${mo}-${d}T${h}:${mi}:${sec ?? '00'}${sign}${oh}:${om}`;
}

export function isoToLocalDatetimeInput(iso: string | null | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

// ---------- Catalogos fechados de labels pt-BR ----------

export const JOB_STATUS_LABELS: Record<JobStatus, string> = {
  Draft: 'Rascunho',
  Published: 'Publicada',
  Paused: 'Pausada',
  Closed: 'Fechada',
  Archived: 'Arquivada',
};

export const WORK_MODE_OPTIONS: readonly { value: WorkMode; label: string }[] = [
  { value: 'Remote', label: 'Remoto' },
  { value: 'Hybrid', label: 'Hibrido' },
  { value: 'OnSite', label: 'Presencial' },
];

export const EMPLOYMENT_TYPE_OPTIONS: readonly { value: EmploymentType; label: string }[] = [
  { value: 'FullTime', label: 'Tempo integral' },
  { value: 'PartTime', label: 'Meio periodo' },
  { value: 'Contract', label: 'Contrato' },
  { value: 'Temporary', label: 'Temporario' },
  { value: 'Internship', label: 'Estagio' },
  { value: 'Freelance', label: 'Freelance' },
];

export const SENIORITY_OPTIONS: readonly { value: SeniorityLevel; label: string }[] = [
  { value: 'Intern', label: 'Estagiario' },
  { value: 'Junior', label: 'Junior' },
  { value: 'Mid', label: 'Pleno' },
  { value: 'Senior', label: 'Senior' },
  { value: 'Lead', label: 'Lead / Especialista' },
  { value: 'Director', label: 'Diretoria' },
];

export const REQUIREMENT_KIND_OPTIONS: readonly { value: RequirementKind; label: string }[] = [
  { value: 'Skill', label: 'Habilidade' },
  { value: 'Experience', label: 'Experiencia' },
  { value: 'Education', label: 'Formacao' },
  { value: 'Language', label: 'Idioma' },
  { value: 'Other', label: 'Outro' },
];

export const CONFIGURABLE_STAGE_KIND_OPTIONS: readonly { value: StageKind; label: string }[] = [
  { value: 'ResumeScreening', label: 'Triagem de curriculo' },
  { value: 'Assessment', label: 'Avaliacao tecnica' },
  { value: 'Interview', label: 'Entrevista' },
  { value: 'Custom', label: 'Personalizada' },
];

export const APPLICATION_STATUS_OPTIONS: readonly { value: ApplicationStatus; label: string }[] = [
  { value: 'Active', label: 'Ativas' },
  { value: 'Hired', label: 'Contratadas' },
  { value: 'Rejected', label: 'Rejeitadas' },
  { value: 'Withdrawn', label: 'Retiradas' },
];

export const REJECTION_REASON_OPTIONS: readonly { value: RejectionReasonCode; label: string }[] = [
  { value: 'RequirementsNotMet', label: 'Requisitos da vaga nao atendidos' },
  { value: 'PositionFilled', label: 'Posicao preenchida' },
  { value: 'CandidateDeclined', label: 'Candidato desistiu' },
  { value: 'OtherJobRelated', label: 'Outro motivo relacionado a vaga' },
];

export const MOVE_REASON_OPTIONS: readonly { value: MoveReasonCode; label: string }[] = [
  { value: 'FastTrack', label: 'Avanco acelerado' },
  { value: 'Correction', label: 'Correcao de etapa' },
];

export const REOPEN_REASON_OPTIONS: readonly { value: ReopenReasonCode; label: string }[] = [
  { value: 'Reconsidered', label: 'Candidatura reconsiderada' },
  { value: 'ErrorCorrection', label: 'Correcao de erro' },
];

export const RECOMMENDATION_OPTIONS: readonly { value: Recommendation; label: string }[] = [
  { value: 'StrongNo', label: 'Forte nao' },
  { value: 'No', label: 'Nao' },
  { value: 'Yes', label: 'Sim' },
  { value: 'StrongYes', label: 'Forte sim' },
];

export const QUESTION_KIND_OPTIONS: readonly { value: QuestionKind; label: string }[] = [
  { value: 'SingleChoice', label: 'Escolha unica' },
  { value: 'MultiChoice', label: 'Multipla escolha' },
  { value: 'ShortText', label: 'Texto curto' },
  { value: 'LongText', label: 'Texto longo' },
];

export const INTERVIEW_MODE_OPTIONS: readonly { value: InterviewMode; label: string }[] = [
  { value: 'Online', label: 'Online' },
  { value: 'OnSite', label: 'Presencial' },
];

export const INTERVIEW_STATUS_LABELS: Record<InterviewStatus, string> = {
  Proposed: 'Proposta',
  Confirmed: 'Confirmada',
  DeclinedByCandidate: 'Recusada pelo candidato',
  Cancelled: 'Cancelada',
  Completed: 'Concluida',
};
