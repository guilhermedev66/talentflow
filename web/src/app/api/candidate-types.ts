import { HttpContext, HttpResponse } from '@angular/common/http';
import { IF_MATCH } from '../core/http/http-tokens';

/** Corpo + ETag do servidor (valor exato, com aspas), para devolver em If-Match na mutacao. */
export interface Versioned<T> {
  body: T;
  etag: string | null;
}

export function versioned<T>(response: HttpResponse<T>): Versioned<T> {
  return { body: response.body as T, etag: response.headers.get('ETag') };
}

export function ifMatch(etag: string | null): HttpContext {
  return new HttpContext().set(IF_MATCH, etag);
}

export interface Page<T> {
  items: T[];
  page: number;
  pageSize: number;
  hasMore: boolean;
}

export type Visibility = 'Private' | 'VisibleToApplied';

export interface CandidateProfile {
  id: string;
  fullName: string;
  headline: string;
  summary: string;
  phone: string | null;
  city: string | null;
  state: string | null;
  country: string | null;
  visibility: Visibility;
  createdAt: string;
  updatedAt: string;
}

export type ProfileInput = Pick<CandidateProfile, 'fullName' | 'headline' | 'summary' | 'phone' | 'city' | 'state' | 'country' | 'visibility'>;

export interface ResumeMeta {
  id: string;
  originalFileName: string;
  contentType: string;
  sizeBytes: number;
  sha256: string;
  uploadedAt: string;
  isCurrent: boolean;
  scanStatus: string;
}

export interface ApplicationSummary {
  id: string;
  jobId: string;
  jobTitle: string;
  organizationName: string;
  status: string;
  appliedAt: string;
  withdrawnAt: string | null;
  currentStage?: string | null;
}

export interface ApplicationDetail extends ApplicationSummary {
  currentStage: string | null;
  withdrawReason: string | null;
  coverLetter: string | null;
  consent: { shareContactInfo: boolean; shareProfileDetails: boolean; consentAt: string; version: string };
  resume: { contentType: string; sizeBytes: number } | null;
  timeline: { type: string; at: string; stageName: string | null }[];
}

export interface ApplyInput {
  coverLetter: string | null;
  shareContactInfo: boolean;
  shareProfileDetails: boolean;
}

export interface AssessmentSummary {
  id: string;
  applicationId: string;
  jobTitle: string;
  organizationName: string;
  title: string;
  status: 'Pending' | 'InProgress' | 'Submitted' | 'Expired' | 'Cancelled' | string;
  assignedAt: string;
  dueAt: string;
  startedAt: string | null;
  expiresAt: string | null;
  submittedAt: string | null;
  timeLimitMinutes: number | null;
  questionCount: number;
}

export interface AssessmentQuestion {
  id: string;
  order: number;
  kind: 'SingleChoice' | 'MultiChoice' | 'ShortText' | 'LongText' | string;
  prompt: string;
  required: boolean;
  options: { id: string; order: number; text: string }[];
}

export interface AssessmentAnswer {
  questionId: string;
  selectedOptionIds?: string[];
  text?: string | null;
}

export interface AssessmentDetail {
  assessment: AssessmentSummary;
  noticeVersion: string;
  questions: AssessmentQuestion[] | null;
  answers: AssessmentAnswer[] | null;
}

export interface CandidateInterview {
  id: string;
  applicationId: string;
  jobTitle: string;
  organizationName: string;
  startsAt: string;
  durationMinutes: number;
  mode: string;
  status: string;
  location: string | null;
  meetingUrl: string | null;
  leadDisplayName: string | null;
}

export interface FavoriteItem {
  jobId: string;
  available: boolean;
  favoritedAt: string | null;
  job: { id: string; title: string; location: string; workMode: string; organization: { name: string } } | null;
}

export interface InboxItem {
  id: string;
  type: string;
  payload: Record<string, unknown>;
  createdAt: string;
  readAt: string | null;
}

export interface NotificationPreference {
  type: string;
  optional: boolean;
  enabled: boolean;
}

export interface DeletionRequest {
  id: string;
  status: string;
  requestedAt: string;
  scheduledFor: string | null;
}
