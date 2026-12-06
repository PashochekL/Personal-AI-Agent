import {CommonModule} from '@angular/common';
import {HttpErrorResponse} from '@angular/common/http';
import {AfterViewChecked, Component, computed, effect, ElementRef, inject, signal, ViewChild} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {firstValueFrom} from 'rxjs';
import {TuiButton, TuiInput, TuiLoader, TuiRoot, TuiTextfield} from '@taiga-ui/core';
import {TuiTextarea} from '@taiga-ui/kit';
import {AgentTask, ChatMessage, ConsoleCatalog, DamirApiService, SessionSummary, TokenUsage} from './damir-api.service';

type ChatPreview = {id: string; title: string; preview: string; time: string; active?: boolean};

@Component({
  selector: 'app-root',
  imports: [CommonModule, FormsModule, TuiRoot, TuiButton, TuiInput, TuiLoader, TuiTextfield, TuiTextarea],
  templateUrl: './app.html',
  styleUrl: './app.scss',
})
export class App implements AfterViewChecked {
  private readonly api = inject(DamirApiService);
  @ViewChild('messageList') private messageList?: ElementRef<HTMLElement>;
  private scrollMessagesToBottom = false;
  private readonly messageScrollEffect = effect(() => {
    this.messages();
    this.scrollMessagesToBottom = true;
  });

  protected readonly chats = signal<ChatPreview[]>([]);
  protected readonly messages = signal<ChatMessage[]>([]);
  protected readonly connected = signal(false);
  protected readonly connecting = signal(false);
  protected readonly sending = signal(false);
  protected readonly showSettings = signal(false);
  protected readonly statusText = signal('Backend не подключён');
  protected readonly composer = signal('');
  protected readonly searchQuery = signal('');
  protected readonly backendUrl = signal('/api');
  protected readonly backendKey = signal('');
  protected readonly selectedModel = signal('gpt-6.1-sol');
  protected readonly selectedSkill = signal('');
  protected readonly catalog = signal<ConsoleCatalog | null>(null);
  protected readonly currentTask = signal<AgentTask | null>(null);
  protected readonly tokenUsage = signal<TokenUsage | null>(null);
  private readonly liveSessionId = signal<string | null>(null);
  protected readonly currentChat = computed(() => this.chats().find(chat => chat.active));
  protected readonly filteredChats = computed(() => {
    const query = this.searchQuery().trim().toLocaleLowerCase('ru-RU');
    if (!query) return this.chats();
    return this.chats().filter(chat => `${chat.title} ${chat.preview}`.toLocaleLowerCase('ru-RU').includes(query));
  });

  ngAfterViewChecked(): void {
    if (!this.scrollMessagesToBottom || !this.messageList) return;
    this.scrollMessagesToBottom = false;
    const element = this.messageList.nativeElement;
    element.scrollTo({top: element.scrollHeight, behavior: 'smooth'});
  }

  constructor() {
    this.backendKey.set(localStorage.getItem('damir.backendKey') ?? '');
    this.backendUrl.set(localStorage.getItem('damir.backendUrl') ?? '/api');
    this.api.configure(this.backendUrl(), this.backendKey());
  }

  protected async connect(): Promise<void> {
    const key = this.backendKey().trim();
    if (!key) {
      this.statusText.set('Введите backend API key');
      this.showSettings.set(true);
      return;
    }
    this.connecting.set(true);
    this.statusText.set('Подключение…');
    const url = this.backendUrl().trim() || '/api';
    this.backendKey.set(key);
    this.backendUrl.set(url);
    localStorage.setItem('damir.backendKey', key);
    localStorage.setItem('damir.backendUrl', url);
    this.api.configure(url, key);
    try {
      const catalog = await firstValueFrom(this.api.catalog());
      this.catalog.set(catalog);
      const model = catalog.models.includes(catalog.defaultModel) ? catalog.defaultModel : catalog.models[0] ?? catalog.defaultModel;
      this.selectedModel.set(model);
      this.connected.set(true);
      this.statusText.set('Backend подключён');
      await this.loadHistory();
    } catch (error) {
      if (this.clearInvalidKey(error)) return;
      this.connected.set(false);
      this.statusText.set('Не удалось подключиться');
    } finally {
      this.connecting.set(false);
    }
  }

  protected async createChat(): Promise<void> {
    let id = 'local-' + Date.now();
    if (this.connected()) {
      const session = await firstValueFrom(this.api.createSession());
      id = session.sessionId;
      this.liveSessionId.set(id);
      this.api.setSession(id);
    }
    this.chats.update(chats => chats.map(chat => ({...chat, active: false})));
    this.chats.update(chats => [{id, title: 'Новый чат', preview: 'Пока пусто', time: 'сейчас', active: true}, ...chats]);
    this.messages.set([]);
    this.tokenUsage.set(null);
  }

  protected selectChat(id: string): void {
    this.chats.update(chats => chats.map(chat => ({...chat, active: chat.id === id})));
    if (id.startsWith('local-')) this.messages.set([]);
  }

  protected async openChat(id: string): Promise<void> {
    this.chats.update(chats => chats.map(chat => ({...chat, active: chat.id === id})));
    if (id.startsWith('local-')) {
      this.messages.set([]);
      this.tokenUsage.set(null);
      return;
    }
    this.liveSessionId.set(id);
    this.api.setSession(id);
    const history = await firstValueFrom(this.api.messages(id));
    this.messages.set(history.filter(message => message.role === 'user' || message.role === 'assistant').map(message => ({...message, time: 'из истории'})));
    await this.refreshUsage(id);
  }

  protected async send(): Promise<void> {
    const text = this.composer().trim();
    if (!text || this.sending()) return;
    this.messages.update(items => [...items, {role: 'user', content: text, time: 'сейчас'}]);
    this.chats.update(chats => chats.map(chat => chat.active ? {
      ...chat,
      title: chat.title === 'Новый чат' ? text.slice(0, 34) : chat.title,
      preview: text.slice(0, 54),
      time: 'сейчас',
    } : chat));
    this.composer.set('');
    if (!this.connected()) {
      this.messages.update(items => [...items, {role: 'assistant', content: 'Это демонстрационный режим. Откройте настройки справа и подключите backend Дамира.', time: 'сейчас'}]);
      return;
    }
    this.sending.set(true);
    try {
      const session = await this.startLiveSession();
      let task: AgentTask;
      try {
        task = await firstValueFrom(this.api.submit(session, text, this.selectedModel(), this.selectedSkill() || null));
      } catch (error) {
        const fallback = this.fallbackModel(this.selectedModel());
        if (!this.isBadRequest(error) || fallback === null) throw error;
        this.selectedModel.set(fallback);
        task = await firstValueFrom(this.api.submit(session, text, fallback, this.selectedSkill() || null));
      }
      this.currentTask.set(task);
      let completed = await this.waitForTask(task.taskId);
      if (this.isModelGateway400(completed)) {
        const fallback = this.fallbackModel(this.selectedModel());
        if (fallback !== null) {
          this.selectedModel.set(fallback);
          task = await firstValueFrom(this.api.submit(session, text, fallback, this.selectedSkill() || null));
          this.currentTask.set(task);
          completed = await this.waitForTask(task.taskId);
        }
      }
      const result = completed.result;
      await this.refreshUsage(session);
      if (result?.response) this.messages.update(items => [...items, {role: 'assistant', content: result.response ?? '', time: 'сейчас'}]);
      if (result?.error) this.messages.update(items => [...items, {role: 'assistant', content: result.error ?? '', time: 'ошибка', error: true}]);
    } catch (error) {
      this.clearInvalidKey(error);
      this.messages.update(items => [...items, {role: 'assistant', content: 'Backend не ответил. Проверьте подключение и состояние контейнеров.', time: 'ошибка', error: true}]);
    } finally {
      this.currentTask.set(null);
      this.sending.set(false);
    }
  }

  protected async cancel(): Promise<void> {
    const task = this.currentTask();
    if (task) await firstValueFrom(this.api.cancel(task.taskId));
  }

  protected async onComposerKeydown(event: KeyboardEvent): Promise<void> {
    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      await this.send();
    }
  }

  protected updateBackendKey(value: string): void {
    this.backendKey.set(value);
    if (value.trim()) localStorage.setItem('damir.backendKey', value);
    else localStorage.removeItem('damir.backendKey');
  }

  protected updateBackendUrl(value: string): void {
    this.backendUrl.set(value);
    localStorage.setItem('damir.backendUrl', value || '/api');
  }

  private async startLiveSession(forceNew = false): Promise<string> {
    if (!forceNew && this.liveSessionId()) return this.liveSessionId()!;
    const session = await firstValueFrom(this.api.createSession());
    this.liveSessionId.set(session.sessionId);
    this.api.setSession(session.sessionId);
    const history = await firstValueFrom(this.api.messages(session.sessionId));
    this.messages.set(history.filter(message => message.role === 'user' || message.role === 'assistant').map(message => ({...message, time: 'из истории'})));
    return session.sessionId;
  }

  private async loadHistory(): Promise<void> {
    const sessions = await firstValueFrom(this.api.sessions());
    this.chats.set(sessions.map((session, index) => this.toChatPreview(session, index === 0)));
    if (sessions.length > 0) await this.openChat(sessions[0].sessionId);
    else await this.startLiveSession(true);
  }

  private toChatPreview(session: SessionSummary, active = false): ChatPreview {
    return {id: session.sessionId, title: session.title || 'Новый чат', preview: session.preview, time: this.formatTime(session.updatedAt), active};
  }

  private formatTime(value: string): string {
    const date = new Date(value);
    return Number.isNaN(date.valueOf()) ? '' : date.toLocaleTimeString('ru-RU', {hour: '2-digit', minute: '2-digit'});
  }

  private async waitForTask(taskId: string): Promise<AgentTask> {
    while (true) {
      const task = await firstValueFrom(this.api.task(taskId));
      this.currentTask.set(task);
      if (!['PENDING', 'RUNNING'].includes(task.status)) return task;
      await new Promise(resolve => setTimeout(resolve, 350));
    }
  }

  protected formatTokens(value: number): string {
    return value >= 1000 ? `${(value / 1000).toFixed(value >= 10000 ? 0 : 1)}k` : String(value);
  }

  private async refreshUsage(sessionId: string): Promise<void> {
    try { this.tokenUsage.set(await firstValueFrom(this.api.usage(sessionId))); }
    catch { this.tokenUsage.set(null); }
  }

  private fallbackModel(current: string): string | null {
    const models = this.catalog()?.models ?? [];
    const preferred = models.find(model => model === 'gpt-6-luna' && model !== current);
    return preferred ?? models.find(model => model !== current) ?? null;
  }

  private isBadRequest(error: unknown): boolean {
    return error instanceof HttpErrorResponse && error.status === 400;
  }

  private isModelGateway400(task: AgentTask): boolean {
    const error = task.result?.error ?? '';
    return error.includes('LLM') && error.includes('HTTP 400');
  }

  private clearInvalidKey(error: unknown): boolean {
    if (!(error instanceof HttpErrorResponse) || ![401, 403].includes(error.status)) return false;
    this.backendKey.set('');
    localStorage.removeItem('damir.backendKey');
    this.connected.set(false);
    this.catalog.set(null);
    this.statusText.set('Ключ backend недействителен или больше не имеет доступа');
    this.showSettings.set(true);
    return true;
  }
}
