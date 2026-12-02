/** DTOs e tipos do portal recrutador (espelham exatamente os controllers de src/TalentFlow.Api/Controllers). */

export interface WithEtag<T> {
  data: T;
  etag: string | null;
}

export interface PagedResult<T> {
  items: T[];
  page: number;
  pageSize: number;
  total: number;
}

// ---------- Jobs (M3) ----------

export type JobStatus = 'Draft' | 'Published' | 'Paused' | 'Closed' | 'Archived';
export type WorkMode = 'OnSite' | 'Hybrid' | 'Remote';
export type EmploymentType = 'FullTime' | 'PartTime' | 'Contract' | 'Temporary' | 'Internship' | 'Freelance';
export type SeniorityLevel = 'Intern' | 'Junior' | 'Mid' | 'Senior' | 'Lead' | 'Director';
export type RequirementKind = 'Skill' | 'Experience' | 'Education' | 'Language' | 'Other';
export type JobTransitionAction = 'publish' | 'pause' | 'resume' | 'close' | 'archive';

export interface RecruiterJob {
  id: string;
  title: string;
  description: string;
  location: string;
  workMode: WorkMode;
  employmentType: EmploymentType;
  seniority: SeniorityLevel;
  salaryMin: number | null;
  salaryMax: number | null;
  currency: string | null;
  showSalary: boolean;
  status: JobStatus;
  createdAt: string;
  updatedAt: string;
  publishedAt: string | null;
  closedAt: string | null;
  closesAt: string | null;
}

export interface JobRequirement {
  id: string;
  kind: RequirementKind;
  text: string;
  isRequired: boolean;
  minYears: number | null;
}

export interface RecruiterJobDetail {
  job: RecruiterJob;
  requirements: JobRequirement[];
}

export interface JobStatusHistoryItem {
  id: string;
  from: JobStatus;
  to: JobStatus;
  byUserId: string;
  at: string;
  reason: string | null;
}

export interface JobWriteRequest {
  title: string;
  description: string;
  location: string;
  workMode: WorkMode;
  employmentType: EmploymentType;
  seniority: SeniorityLevel;
  salaryMin: number | null;
  salaryMax: number | null;
  currency: string | null;
  showSalary: boolean;
  closesAt: string | null;
}

export interface JobRequirementRequest {
  kind: RequirementKind;
  text: string;
  isRequired: boolean;
  minYears: number | null;
}

// ---------- Stages & Pipeline (M5) ----------

export type StageKind =
  | 'Application'
  | 'ResumeScreening'
  | 'Assessment'
  | 'Interview'
  | 'Offer'
  | 'Hired'
  | 'Custom';

export interface JobStage {
  id: string;
  name: string;
  order: number;
  kind: StageKind;
  visibleToCandidate: boolean;
  applicationCount: number;
}

export interface AddStageRequest {
  name: string;
  kind: StageKind;
  visibleToCandidate: boolean;
  position: number;
}

export interface UpdateStageRequest {
  name: string;
  visibleToCandidate: boolean;
}

export type ApplicationStatus = 'Active' | 'Withdrawn' | 'Rejected' | 'Hired';
export type PipelineSort = 'stageEnteredAt' | 'appliedAt';

export type RejectionReasonCode = 'RequirementsNotMet' | 'PositionFilled' | 'CandidateDeclined' | 'OtherJobRelated';
export type MoveReasonCode = 'FastTrack' | 'Correction';
export type ReopenReasonCode = 'Reconsidered' | 'ErrorCorrection';
export type ReasonCode = RejectionReasonCode | MoveReasonCode | ReopenReasonCode;

export interface PipelineCard {
  applicationId: string;
  fullName: string | null;
  headline: string | null;
  city: string | null;
  state: string | null;
  country: string | null;
  appliedAt: string;
  stageEnteredAt: string;
  status: ApplicationStatus;
}

export interface PipelineStageColumn {
  id: string;
  name: string;
  order: number;
  kind: StageKind;
  visibleToCandidate: boolean;
  count: number;
  countCapped: boolean;
  hasMore: boolean;
  cards: PipelineCard[];
}

export interface KanbanBoard {
  stages: PipelineStageColumn[];
  page: number;
  pageSize: number;
}

export interface ApplicationStateResult {
  applicationId: string;
  status: ApplicationStatus;
  currentStageId: string;
  stageEnteredAt: string;
}

// ---------- Applications, Notes & Evaluations (M4 / M5) ----------

export interface RecruiterApplicationItem {
  id: string;
  status: ApplicationStatus;
  appliedAt: string;
  withdrawnAt: string | null;
  fullName: string | null;
  headline: string | null;
  shareProfileDetails: boolean;
  stageId: string;
  stageName: string | null;
  stageOrder: number | null;
}

export interface RecruiterApplicationPage {
  items: RecruiterApplicationItem[];
  page: number;
  pageSize: number;
  hasMore: boolean;
}

export interface ApplicationStageInfo {
  id: string;
  name: string;
  order: number;
  kind: StageKind;
}

export interface ApplicationMovementItem {
  at: string;
  fromStageName: string | null;
  toStageName: string | null;
  fromStatus: ApplicationStatus;
  toStatus: ApplicationStatus;
  reasonCode: ReasonCode | null;
  note: string | null;
  actor: { displayName: string } | null;
}

export interface ApplicationEventItem {
  type: string;
  at: string;
}

export interface ApplicationResumeInfo {
  contentType: string;
  sizeBytes: number;
  sha256: string;
  downloadable: boolean;
}

export interface ApplicationConsentInfo {
  shareContactInfo: boolean;
  shareProfileDetails: boolean;
  consentAt: string;
}

export interface CoreSnapshot {
  fullName?: string | null;
  headline?: string | null;
  city?: string | null;
  state?: string | null;
  country?: string | null;
}

export interface DetailsSnapshot {
  summary?: string | null;
  skills?: string[] | { name?: string }[] | null;
  educations?: { institution?: string; degree?: string; fieldOfStudy?: string | null }[] | null;
  workExperiences?: { company?: string; title?: string; location?: string | null }[] | null;
  certifications?: { name?: string; issuer?: string; credentialUrl?: string | null }[] | null;
  languages?: { language?: string; level?: string }[] | null;
  links?: { type?: string; url?: string }[] | null;
}

export interface ContactSnapshot {
  email?: string | null;
  phone?: string | null;
}

export interface RecruiterApplicationDetail {
  id: string;
  status: ApplicationStatus;
  appliedAt: string;
  withdrawnAt: string | null;
  jobTitle: string;
  coverLetter: string | null;
  core: CoreSnapshot;
  details: DetailsSnapshot | null;
  contact: ContactSnapshot | null;
  resume: ApplicationResumeInfo;
  events: ApplicationEventItem[];
  consent: ApplicationConsentInfo;
  currentStage: ApplicationStageInfo | null;
  stageEnteredAt: string;
  reopenCount: number;
  movements: ApplicationMovementItem[];
}

export type NoteVisibility = 'Author' | 'Team';

export interface ApplicationNoteItem {
  id: string;
  text: string;
  visibility: NoteVisibility;
  createdAt: string;
  updatedAt: string;
  isMine: boolean;
  author: { displayName: string | null };
}

export type Recommendation = 'StrongNo' | 'No' | 'Yes' | 'StrongYes';

export interface CriterionScore {
  criterion: string;
  score: number;
}

export interface EvaluationItem {
  id: string;
  stageId: string;
  stageName: string | null;
  recommendation: Recommendation;
  criteriaScores: CriterionScore[];
  comment: string | null;
  createdAt: string;
  updatedAt: string;
  isMine: boolean;
  evaluator: { displayName: string | null };
}

export interface StageEvaluationSummary {
  stageId: string;
  stageName: string | null;
  counts: { strongNo: number; no: number; yes: number; strongYes: number };
}

export interface EvaluationListResponse {
  items: EvaluationItem[];
  summary: StageEvaluationSummary[];
}

// ---------- Questionnaires & Assessments (M6) ----------

export type QuestionKind = 'SingleChoice' | 'MultiChoice' | 'ShortText' | 'LongText';
export type QuestionnaireVersionStatus = 'Draft' | 'Published' | 'Retired';

export interface QuestionnaireOptionInput {
  text: string;
  isCorrect: boolean;
}

export interface QuestionnaireQuestionInput {
  kind: QuestionKind;
  prompt: string;
  required: boolean;
  points: number | null;
  options: QuestionnaireOptionInput[];
}

export interface QuestionnaireOption {
  id: string;
  order: number;
  text: string;
  isCorrect: boolean;
}

export interface QuestionnaireQuestion {
  id: string;
  order: number;
  kind: QuestionKind;
  prompt: string;
  required: boolean;
  points: number | null;
  options: QuestionnaireOption[];
}

export interface QuestionnaireVersionSummary {
  id: string;
  number: number;
  status: QuestionnaireVersionStatus;
  title: string;
  timeLimitMinutes: number | null;
  publishedAt: string | null;
  retiredAt: string | null;
}

export interface QuestionnaireVersionDetail extends QuestionnaireVersionSummary {
  questionnaireId: string;
  createdAt: string;
  updatedAt: string;
  questions: QuestionnaireQuestion[];
}

export interface QuestionnaireListItem {
  id: string;
  title: string;
  createdAt: string;
  archivedAt: string | null;
  versionCount: number;
  latestVersion: number | null;
  latestStatus: QuestionnaireVersionStatus | null;
}

export interface QuestionnairePage {
  items: QuestionnaireListItem[];
  page: number;
  pageSize: number;
  hasMore: boolean;
}

export interface QuestionnaireDetail {
  id: string;
  title: string;
  createdAt: string;
  archivedAt: string | null;
  versions: QuestionnaireVersionSummary[];
}

export interface CreateQuestionnaireResponse {
  id: string;
  title: string;
  version: QuestionnaireVersionDetail;
}

export type AssignmentStatus = 'Pending' | 'InProgress' | 'Submitted' | 'Expired' | 'Cancelled';
export type AssessmentReveal = 'Visible' | 'PendingOwnEvaluation' | 'NotSubmitted' | 'Hidden';

export interface AssignmentSummary {
  id: string;
  versionId: string;
  title: string;
  versionNumber: number;
  status: AssignmentStatus;
  assignedAt: string;
  dueAt: string;
  startedAt: string | null;
  submittedAt: string | null;
  cancelledAt: string | null;
  expiredAt: string | null;
}

export interface AssessmentAnswerView {
  questionId: string;
  order: number;
  kind: QuestionKind;
  prompt: string;
  selectedOptions: string[];
  text: string | null;
}

export interface AssessmentResultView {
  objectiveScore: number | null;
  objectiveMax: number | null;
}

export interface AssignmentDetail {
  assignment: AssignmentSummary;
  reveal: AssessmentReveal;
  answers: AssessmentAnswerView[] | null;
  result: AssessmentResultView | null;
}

// ---------- Interviews & Interviewers (M7) ----------

export type InterviewMode = 'Online' | 'OnSite';
export type InterviewStatus = 'Proposed' | 'Confirmed' | 'DeclinedByCandidate' | 'Cancelled' | 'Completed';
export type ParticipantRole = 'Lead' | 'Panel';

export interface InterviewParticipantView {
  userId: string;
  displayName: string;
  role: ParticipantRole;
}

export interface RecruiterInterviewView {
  id: string;
  applicationId: string;
  startsAt: string;
  endsAt: string;
  durationMinutes: number;
  mode: InterviewMode;
  location: string | null;
  meetingUrl: string | null;
  status: InterviewStatus;
  version: number;
  createdAt: string;
  participants: InterviewParticipantView[];
}

export interface InterviewerItem {
  userId: string;
  displayName: string;
}

export interface InterviewerPage {
  items: InterviewerItem[];
  page: number;
  pageSize: number;
  hasMore: boolean;
}

export interface ScheduleInterviewRequest {
  startsAt: string;
  durationMinutes: number;
  mode: InterviewMode;
  location: string | null;
  meetingUrl: string | null;
  participants: { userId: string; role: ParticipantRole }[];
}

export interface RescheduleInterviewRequest {
  startsAt: string;
  durationMinutes: number;
  mode: InterviewMode;
  location: string | null;
  meetingUrl: string | null;
}
