import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { DispatchApi, IntakeResult, PolicyType, QueueItem, RequestDetail } from './dispatch-api';

@Component({
  selector: 'app-root',
  imports: [FormsModule, DatePipe, DecimalPipe],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App implements OnInit {
  private readonly api = inject(DispatchApi);

  readonly policy = signal<PolicyType[]>([]);
  readonly queue = signal<QueueItem[]>([]);
  readonly filter = signal('');
  readonly selected = signal<RequestDetail | null>(null);
  readonly lastResult = signal<IntakeResult | null>(null);
  readonly error = signal<string | null>(null);

  form = { type: '', lat: null as number | null, lon: null as number | null, address: '' };

  readonly modeOf = computed(() => new Map(this.policy().map(p => [p.type, p.mode])));
  readonly pendingSuggestions = computed(() => this.queue().filter(q => q.request.suggestedParentId).length);

  dispatcherKey = '';

  ngOnInit(): void {
    try { this.dispatcherKey = sessionStorage.getItem('dispatcherKey') ?? ''; } catch { /* storage unavailable */ }
    this.api.key = this.dispatcherKey;
    this.api.policy().subscribe({
      next: p => { this.policy.set(p); if (!this.form.type && p.length) this.form.type = p[0].type; },
      error: () => this.error.set('Could not load the duplicate policy. Is the API running?'),
    });
    this.refresh();
  }

  refresh(): void {
    this.api.queue(this.filter() || undefined).subscribe({
      next: q => this.queue.set(q),
      error: e => this.error.set((e as { status?: number }).status === 401
        ? 'Enter the dispatcher key to see the queue.' : 'Could not load the queue.'),
    });
  }

  setKey(key: string): void {
    this.dispatcherKey = key;
    this.api.key = key;
    try { sessionStorage.setItem('dispatcherKey', key); } catch { /* storage unavailable */ }
    this.error.set(null);
    this.refresh();
  }

  setFilter(type: string): void {
    this.filter.set(type);
    this.refresh();
  }

  submit(): void {
    this.error.set(null);
    const address = this.form.address.trim() || null;
    this.api.submit({ type: this.form.type, lat: this.form.lat, lon: this.form.lon, address }).subscribe({
      next: r => { this.lastResult.set(r); this.refresh(); },
      error: e => this.error.set(this.describe(e)),
    });
  }

  confirm(id: string): void { this.act(this.api.confirm(id)); }
  reject(id: string): void { this.act(this.api.reject(id)); }
  unlink(id: string): void { this.act(this.api.unlink(id)); }
  close(id: string): void { this.act(this.api.close(id)); }

  open(id: string): void {
    this.api.detail(id).subscribe({ next: d => this.selected.set(d), error: e => this.error.set(this.describe(e)) });
  }

  private act(call: { subscribe: (o: { next: () => void; error: (e: unknown) => void }) => unknown }): void {
    this.error.set(null);
    call.subscribe({
      next: () => {
        this.lastResult.set(null);
        this.refresh();
        const sel = this.selected();
        if (sel) this.open(sel.request.id);
      },
      error: e => this.error.set(this.describe(e)),
    });
  }

  private describe(e: unknown): string {
    const err = e as { error?: { error?: string; errors?: Record<string, string[]> }; status?: number };
    if (err.error?.error) return err.error.error;
    if (err.error?.errors) return Object.entries(err.error.errors).map(([k, v]) => `${k}: ${v.join(', ')}`).join('; ');
    return `Request failed${err.status ? ` (${err.status})` : ''}.`;
  }
}
