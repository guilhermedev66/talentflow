import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from '../../environments/environment';

export type AnalyticsPeriod = '30d' | '90d' | '365d';
export interface MetricValue { suppressed: boolean; count?: number | null; }
export interface AnalyticsWindow { period: string; from: string; to: string; }
export interface AnalyticsOverview { window: AnalyticsWindow; applications: MetricValue; hires: MetricValue; interviews: MetricValue; }
export interface FunnelStage { stageId: string; name: string; order: number; kind: string; reached: MetricValue; }
export interface AnalyticsFunnel { window: AnalyticsWindow; applied: MetricValue; stages: FunnelStage[]; outcomes: { rejected: MetricValue; withdrawn: MetricValue; hired: MetricValue; }; }
export interface StageTime { stageId: string; name: string; order: number; kind: string; suppressed: boolean; sampleSize?: number | null; medianHours?: number | null; }
export interface AnalyticsStageTimes { window: AnalyticsWindow; stages: StageTime[]; }
export interface InterviewStatus { status: string; candidates: MetricValue; }
export interface AnalyticsInterviews { window: AnalyticsWindow; total: MetricValue; byStatus: InterviewStatus[]; }
export interface OrganizationJob { id: string; title: string; status: string; }
export interface OrganizationJobPage { items: OrganizationJob[]; page: number; pageSize: number; total: number; }

@Injectable({ providedIn: 'root' })
export class AdminAnalyticsApi {
  private readonly http = inject(HttpClient);
  private base(orgId: string): string { return `${environment.apiBaseUrl}/organizations/${encodeURIComponent(orgId)}`; }
  private period(period: AnalyticsPeriod): HttpParams { return new HttpParams().set('period', period); }
  jobs(orgId: string): Observable<OrganizationJobPage> {
    return this.http.get<OrganizationJobPage>(`${this.base(orgId)}/jobs`, { params: new HttpParams().set('pageSize', 50) });
  }
  overview(orgId: string, period: AnalyticsPeriod): Observable<AnalyticsOverview> {
    return this.http.get<AnalyticsOverview>(`${this.base(orgId)}/analytics/overview`, { params: this.period(period) });
  }
  funnel(orgId: string, jobId: string, period: AnalyticsPeriod): Observable<AnalyticsFunnel> {
    return this.http.get<AnalyticsFunnel>(`${this.base(orgId)}/analytics/jobs/${encodeURIComponent(jobId)}/funnel`, { params: this.period(period) });
  }
  stageTimes(orgId: string, jobId: string, period: AnalyticsPeriod): Observable<AnalyticsStageTimes> {
    return this.http.get<AnalyticsStageTimes>(`${this.base(orgId)}/analytics/jobs/${encodeURIComponent(jobId)}/stage-times`, { params: this.period(period) });
  }
  interviews(orgId: string, period: AnalyticsPeriod): Observable<AnalyticsInterviews> {
    return this.http.get<AnalyticsInterviews>(`${this.base(orgId)}/analytics/interviews`, { params: this.period(period) });
  }
}
