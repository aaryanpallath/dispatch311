import { HttpClient, HttpHeaders } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

export interface PolicyType { type: string; mode: 'auto' | 'suggest'; radiusMeters: number; windowHours: number; }
export interface RequestView {
  id: string; type: string; created: string; lat: number | null; lon: number | null; address: string | null;
  status: 'open' | 'closed'; parentId: string | null; suggestedParentId: string | null; mergeMode: string | null;
}
export interface QueueItem { request: RequestView; duplicates: number; }
export interface IntakeResult {
  id: string; decision: 'new' | 'merged' | 'suggested'; parentId: string | null;
  distanceMeters: number | null; ageHours: number | null;
}
export interface NewRequest { type: string; lat: number | null; lon: number | null; address: string | null; }
export interface RequestDetail { request: RequestView; duplicates: RequestView[]; }

/** Thin client for the Dispatch311 API (proxied to /api in development, see proxy.conf.json). */
@Injectable({ providedIn: 'root' })
export class DispatchApi {
  private readonly http = inject(HttpClient);
  /** Dispatcher key for queue and dispatcher actions; kept for this browser tab only. */
  key = '';

  private get auth() { return { headers: new HttpHeaders({ 'X-Dispatcher-Key': this.key }) }; }

  policy(): Observable<PolicyType[]> { return this.http.get<PolicyType[]>('/api/policy'); }
  queue(type?: string): Observable<QueueItem[]> {
    return this.http.get<QueueItem[]>('/api/queue', { ...this.auth, params: type ? { type } : {} });
  }
  detail(id: string): Observable<RequestDetail> { return this.http.get<RequestDetail>(`/api/requests/${id}`, this.auth); }
  submit(req: NewRequest): Observable<IntakeResult> { return this.http.post<IntakeResult>('/api/requests', req); }
  confirm(id: string) { return this.http.post<RequestView>(`/api/requests/${id}/confirm`, null, this.auth); }
  reject(id: string) { return this.http.post<RequestView>(`/api/requests/${id}/reject`, null, this.auth); }
  unlink(id: string) { return this.http.post<RequestView>(`/api/requests/${id}/unlink`, null, this.auth); }
  close(id: string) { return this.http.post<{ closed: number }>(`/api/requests/${id}/close`, null, this.auth); }
}
