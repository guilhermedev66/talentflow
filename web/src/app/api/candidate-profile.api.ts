import { HttpClient, HttpContext } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { environment } from '../../environments/environment';
import { SKIP_AUTH_RETRY } from '../core/http/http-tokens';
import { CandidateProfile, DeletionRequest, ProfileInput, ResumeMeta, Versioned, ifMatch, versioned } from './candidate-types';

const ME = `${environment.apiBaseUrl}/candidates/me`;

export type CollectionName = 'education' | 'experiences' | 'certifications' | 'skills' | 'languages' | 'links';

/** Itens das secoes: `id` do servidor + campos livres (o formulario e dirigido por configuracao). */
export type CollectionItem = { id: string } & Record<string, unknown>;

@Injectable({ providedIn: 'root' })
export class CandidateProfileApi {
  private readonly http = inject(HttpClient);

  /** 404 = ainda sem perfil (a tela trata como "criar"). */
  getProfile(): Observable<Versioned<CandidateProfile>> {
    return this.http.get<CandidateProfile>(`${ME}/profile`, { observe: 'response' }).pipe(map(versioned));
  }

  /** Criacao: sem If-Match. Edicao: If-Match obrigatorio (428/412 tratados pela tela). */
  saveProfile(input: ProfileInput, etag: string | null): Observable<Versioned<CandidateProfile>> {
    return this.http
      .put<CandidateProfile>(`${ME}/profile`, input, { observe: 'response', context: ifMatch(etag) })
      .pipe(map(versioned));
  }

  list(collection: CollectionName): Observable<CollectionItem[]> {
    return this.http.get<CollectionItem[]>(`${ME}/${collection}`);
  }

  create(collection: CollectionName, body: Record<string, unknown>): Observable<CollectionItem> {
    return this.http.post<CollectionItem>(`${ME}/${collection}`, body);
  }

  update(collection: CollectionName, id: string, body: Record<string, unknown>): Observable<CollectionItem> {
    return this.http.put<CollectionItem>(`${ME}/${collection}/${encodeURIComponent(id)}`, body);
  }

  remove(collection: CollectionName, id: string): Observable<void> {
    return this.http.delete<void>(`${ME}/${collection}/${encodeURIComponent(id)}`);
  }

  // Curriculos
  listResumes(): Observable<ResumeMeta[]> {
    return this.http.get<ResumeMeta[]>(`${ME}/resumes`);
  }

  uploadResume(file: File): Observable<ResumeMeta> {
    const form = new FormData();
    form.append('file', file, file.name);
    return this.http.post<ResumeMeta>(`${ME}/resumes`, form);
  }

  downloadResume(id: string): Observable<Blob> {
    return this.http.get(`${ME}/resumes/${encodeURIComponent(id)}/download`, { responseType: 'blob' });
  }

  setCurrentResume(id: string): Observable<ResumeMeta> {
    return this.http.post<ResumeMeta>(`${ME}/resumes/${encodeURIComponent(id)}/set-current`, {});
  }

  deleteResume(id: string): Observable<void> {
    return this.http.delete<void>(`${ME}/resumes/${encodeURIComponent(id)}`);
  }

  // Privacidade (senha so no corpo, nunca guardada)
  exportData(password: string): Observable<unknown> {
    return this.http.post<unknown>(`${ME}/data-export`, { password }, { context: new HttpContext().set(SKIP_AUTH_RETRY, true) });
  }

  requestDeletion(password: string): Observable<DeletionRequest> {
    return this.http.post<DeletionRequest>(
      `${ME}/deletion-request`,
      { password },
      { context: new HttpContext().set(SKIP_AUTH_RETRY, true) },
    );
  }

  cancelDeletion(): Observable<void> {
    return this.http.delete<void>(`${ME}/deletion-request`);
  }
}
