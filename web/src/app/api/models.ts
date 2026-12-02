export type GlobalRole = 'Candidate' | 'PlatformAdmin' | string;
export type OrgRole = 'OrganizationAdmin' | 'Recruiter';

export interface UserProfile {
  id: string;
  email: string;
  displayName: string;
  globalRole: GlobalRole;
}

export interface AuthTokens {
  accessToken: string;
  refreshToken: string;
  accessTokenExpiresAt: string;
}

export interface AuthResult {
  tokens: AuthTokens;
  user: UserProfile;
}

export interface Organization {
  id: string;
  name: string;
  slug: string;
  role: OrgRole;
  createdAt: string;
}

export interface PublicJobItem {
  id: string;
  title: string;
  location: string;
  workMode: string;
  employmentType: string;
  seniority: string;
  publishedAt: string | null;
  closesAt: string | null;
  salary: { min: number | null; max: number | null; currency: string | null } | null;
  organization: { name: string; slug: string };
}

export interface PublicJobPage {
  items: PublicJobItem[];
  page: number;
  pageSize: number;
  total: number;
}

export interface PublicJobDetail extends PublicJobItem {
  description: string;
  requirements: { id: string; kind: string; text: string; isRequired: boolean; minYears: number | null }[];
}
