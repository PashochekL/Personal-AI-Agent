import {Injectable} from '@angular/core';
import {HttpClient, HttpHeaders} from '@angular/common/http';
import {map, Observable} from 'rxjs';

export type ChatMessage = {role: 'user' | 'assistant'; content: string; time: string; error?: boolean};
export type ConsoleCatalog = {defaultModel: string; models: string[]; skills: {name: string; description: string}[]; github: boolean};
export type Session = {sessionId: string};
export type SessionSummary = {sessionId: string; title: string; preview: string; updatedAt: string; channel: string};
export type AgentTask = {taskId: string; sessionId: string; userMessage: string; status: string; result?: {response?: string; error?: string; status: string}};
export type TokenUsage = {input: number; output: number; total: number; missingUsageResponses: number};

type RawCatalog = {default_model: string; models: string[]; skills: {name: string; description: string}[]; github: boolean};
type RawSession = {session_id: string};
type RawSessionSummary = {session_id: string; title: string; preview: string; updated_at: string; channel: string};
type RawTask = {task_id: string; session_id: string; user_message: string; status: string; result?: {session_id: string; response?: string; error?: string; status: string}};
type RawUsage = {input: number; output: number; total: number; missing_usage_responses: number};

@Injectable({providedIn: 'root'})
export class DamirApiService {
  private baseUrl = '/api';
  private apiKey = '';

  constructor(private readonly http: HttpClient) {}

  configure(baseUrl: string, apiKey: string): void {
    this.baseUrl = baseUrl.replace(/\/$/, '') || '/api';
    this.apiKey = apiKey;
  }

  setSession(_sessionId: string): void {}

  catalog(): Observable<ConsoleCatalog> {
    return this.http.get<RawCatalog>(this.url('/console'), {headers: this.headers()}).pipe(map(catalog => ({...catalog, defaultModel: catalog.default_model})));
  }
  createSession(): Observable<Session> {
    return this.http.post<RawSession>(this.url('/sessions'), null, {headers: this.headers()}).pipe(map(session => ({sessionId: session.session_id})));
  }
  sessions(): Observable<SessionSummary[]> {
    return this.http.get<RawSessionSummary[]>(this.url('/sessions'), {headers: this.headers()}).pipe(
      map(sessions => sessions.map(session => ({
        sessionId: session.session_id,
        title: session.title,
        preview: session.preview,
        updatedAt: session.updated_at,
        channel: session.channel,
      }))),
    );
  }
  messages(sessionId: string): Observable<ChatMessage[]> { return this.http.get<ChatMessage[]>(this.url('/sessions/' + sessionId + '/messages'), {headers: this.headers()}); }
  submit(sessionId: string, message: string, model: string | null, skill: string | null): Observable<AgentTask> {
    return this.http.post<RawTask>(this.url('/tasks'), {session_id: sessionId, user_message: message, model, skill, operation: 'chat', channel: 'console'}, {headers: this.headers().set('Idempotency-Key', crypto.randomUUID())}).pipe(map(task => this.taskFromApi(task)));
  }
  task(taskId: string): Observable<AgentTask> { return this.http.get<RawTask>(this.url('/tasks/' + taskId), {headers: this.headers()}).pipe(map(task => this.taskFromApi(task))); }
  cancel(taskId: string): Observable<AgentTask> { return this.http.post<RawTask>(this.url('/tasks/' + taskId + '/cancel'), null, {headers: this.headers()}).pipe(map(task => this.taskFromApi(task))); }
  usage(sessionId: string): Observable<TokenUsage> { return this.http.get<RawUsage>(this.url('/sessions/' + sessionId + '/usage'), {headers: this.headers()}).pipe(map(usage => ({input: usage.input, output: usage.output, total: usage.total, missingUsageResponses: usage.missing_usage_responses}))); }

  private taskFromApi(task: RawTask): AgentTask {
    return {
      taskId: task.task_id,
      sessionId: task.session_id,
      userMessage: task.user_message,
      status: task.status,
      result: task.result ? {response: task.result.response, error: task.result.error, status: task.result.status} : undefined,
    };
  }

  private url(path: string): string { return this.baseUrl + path; }
  private headers(): HttpHeaders { return new HttpHeaders({Authorization: 'Bearer ' + this.apiKey}); }
}
