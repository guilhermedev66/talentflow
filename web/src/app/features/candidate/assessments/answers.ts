import { AssessmentAnswer, AssessmentQuestion } from '../../../api/candidate-types';

export interface AnswerState {
  selected: string[];
  text: string;
}
export type AnswerMap = Record<string, AnswerState>;

const isChoice = (q: AssessmentQuestion) => q.kind === 'SingleChoice' || q.kind === 'MultiChoice';

export function emptyAnswers(questions: AssessmentQuestion[], draft: AssessmentAnswer[] | null): AnswerMap {
  const map: AnswerMap = {};
  for (const q of questions) map[q.id] = { selected: [], text: '' };
  for (const a of draft ?? []) {
    if (map[a.questionId]) map[a.questionId] = { selected: [...(a.selectedOptionIds ?? [])], text: a.text ?? '' };
  }
  return map;
}

/** Corpo enviado ao servidor: opcoes so em questoes de escolha, texto so em questoes de texto (texto em escolha = 400). */
export function toPayload(questions: AssessmentQuestion[], map: AnswerMap): AssessmentAnswer[] {
  const out: AssessmentAnswer[] = [];
  for (const q of questions) {
    const state = map[q.id];
    if (!state) continue;
    if (isChoice(q)) {
      if (state.selected.length > 0) out.push({ questionId: q.id, selectedOptionIds: [...state.selected] });
    } else if (state.text.trim() !== '') {
      out.push({ questionId: q.id, text: state.text });
    }
  }
  return out;
}

export function textLimit(q: AssessmentQuestion): number {
  return q.kind === 'ShortText' ? 500 : 4000;
}

/** Ids das questoes obrigatorias sem resposta (o servidor revalida; isto so evita ida e volta). */
export function missingRequired(questions: AssessmentQuestion[], map: AnswerMap): string[] {
  return questions
    .filter((q) => q.required)
    .filter((q) => (isChoice(q) ? (map[q.id]?.selected.length ?? 0) === 0 : (map[q.id]?.text.trim() ?? '') === ''))
    .map((q) => q.id);
}

/** Texto curto nao pode ter quebra de linha; limites 500/4000. */
export function textProblem(q: AssessmentQuestion, text: string): 'length' | 'newline' | null {
  if (text.length > textLimit(q)) return 'length';
  if (q.kind === 'ShortText' && /[\r\n]/.test(text)) return 'newline';
  return null;
}

export function remainingSeconds(expiresAt: string | null, now: number): number | null {
  if (!expiresAt) return null;
  return Math.max(0, Math.floor((Date.parse(expiresAt) - now) / 1000));
}

export function formatClock(totalSeconds: number): string {
  const m = Math.floor(totalSeconds / 60);
  const s = totalSeconds % 60;
  return `${m}:${String(s).padStart(2, '0')}`;
}
