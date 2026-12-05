import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import { DocumentDetailResponse } from '../../core/models/document.model';

@Component({
  selector: 'app-document-detail',
  standalone: true,
  imports: [CommonModule, RouterLink],
  template: `
    @if (loading()) {
      <div class="loading">Loading document details...</div>
    } @else if (doc(); as d) {
      <div class="detail-header card">
        <div>
          <div class="title-line">
            <a routerLink="/documents" class="btn btn-sm">← Documents</a>
            <strong class="mono">{{ d.docId }}</strong>
            <span class="badge badge-status-{{ d.status }}">{{ d.status }}</span>
          </div>
          <div class="meta-line">
            File: <strong>{{ d.originalFilename || '—' }}</strong> ·
            Source: {{ d.sourceType }} ·
            Schema: {{ d.targetSchema }} v{{ d.schemaVersion }}
            @if (d.modelName) { · Model: <span class="mono">{{ d.modelName }}</span> }
            @if (d.promptVersion) { · Prompt: <span class="mono">{{ d.promptVersion }}</span> }
          </div>
        </div>
        <div class="header-actions">
          @if (d.status === 'PENDING_REVIEW') {
            <a class="btn btn-primary" [routerLink]="['/reviews', d.docId]">Open Review Workspace →</a>
          }
          <a class="btn" [href]="sourceUrl()" target="_blank">Download Source</a>
        </div>
      </div>

      <div class="tabs">
        @for (t of tabs; track t.id) {
          <button class="tab-btn" [class.active]="activeTab() === t.id" (click)="selectTab(t.id)">
            {{ t.label }}
          </button>
        }
      </div>

      <div class="card tab-body">
        @if (activeTab() === 'events') {
          <table class="mini-table">
            <thead>
              <tr><th>Time</th><th>Event</th><th>Transition</th><th>Details</th></tr>
            </thead>
            <tbody>
              @for (ev of d.events; track ev.eventId) {
                <tr>
                  <td class="mono">{{ ev.createdAt | date:'yyyy-MM-dd HH:mm:ss' }}</td>
                  <td class="mono"><strong>{{ ev.eventType }}</strong></td>
                  <td class="mono">{{ ev.fromStatus || '—' }} → {{ ev.toStatus || '—' }}</td>
                  <td class="mono small-json">{{ ev.detailsJson || '—' }}</td>
                </tr>
              }
            </tbody>
          </table>
        }

        @if (activeTab() === 'audit') {
          @if (d.reviewAudits.length === 0) {
            <div class="empty">No human review audit records yet.</div>
          } @else {
            <table class="mini-table">
              <thead>
                <tr><th>Time</th><th>Reviewer</th><th>Action</th><th>Field</th><th>Note / Diff</th></tr>
              </thead>
              <tbody>
                @for (a of d.reviewAudits; track a.auditId) {
                  <tr>
                    <td class="mono">{{ a.createdAt | date:'yyyy-MM-dd HH:mm:ss' }}</td>
                    <td>{{ a.reviewer || '—' }}</td>
                    <td class="mono"><strong>{{ a.action }}</strong></td>
                    <td class="mono">{{ a.fieldPath || '—' }}</td>
                    <td class="small-json">
                      @if (a.note) { <div><strong>Note:</strong> {{ a.note }}</div> }
                      @if (a.oldValueJson) { <div class="mono"><strong>Old:</strong> {{ a.oldValueJson }}</div> }
                      @if (a.newValueJson) { <div class="mono"><strong>New:</strong> {{ a.newValueJson }}</div> }
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        }

        @if (activeTab() === 'draft') {
          <pre class="json-pre">{{ d.draftJson || '(No Draft JSON yet)' }}</pre>
        }

        @if (activeTab() === 'errors') {
          <pre class="json-pre">{{ d.validationErrors || '(No Validation Errors)' }}</pre>
        }

        @if (activeTab() === 'final') {
          <pre class="json-pre">{{ d.finalJson || '(Not approved yet — no Final JSON)' }}</pre>
        }

        @if (activeTab() === 'representation') {
          <pre class="json-pre">{{ reprJson() || '(Loading or not parsed yet)' }}</pre>
        }

        @if (activeTab() === 'derived') {
          <pre class="json-pre">{{ derivedText() || '(Not generated yet)' }}</pre>
        }
      </div>
    }
  `,
  styles: [`
    .loading, .empty { padding: 30px; text-align: center; color: var(--text-secondary); }
    .detail-header { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 12px; padding: 14px 16px; margin-bottom: 14px; }
    .title-line { display: flex; align-items: center; gap: 10px; }
    .meta-line { font-size: 12px; color: var(--text-secondary); margin-top: 6px; }
    .header-actions { display: flex; gap: 8px; }
    .tabs { display: flex; flex-wrap: wrap; gap: 4px; margin-bottom: -1px; }
    .tab-btn { padding: 8px 14px; border: 1px solid transparent; border-bottom: none; background: transparent; font-weight: 600; font-size: 13px; color: var(--text-secondary); border-radius: 6px 6px 0 0; }
    .tab-btn.active { background: #fff; border-color: var(--border); color: var(--accent); }
    .tab-body { padding: 16px; overflow-x: auto; }
    .mini-table { width: 100%; border-collapse: collapse; font-size: 12px; }
    .mini-table th, .mini-table td { padding: 8px 10px; border-bottom: 1px solid var(--border); text-align: left; vertical-align: top; }
    .mini-table th { background: var(--bg-subtle); color: var(--text-secondary); }
    .small-json { max-width: 480px; word-break: break-all; }
    .json-pre { margin: 0; font-size: 12px; line-height: 1.45; white-space: pre-wrap; word-break: break-word; max-height: 70vh; overflow: auto; background: #0f172a; color: #e2e8f0; padding: 14px; border-radius: 6px; }
  `],
})
export class DocumentDetailComponent implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly api = inject(ApiService);

  readonly tabs = [
    { id: 'events', label: 'Lifecycle Events' },
    { id: 'final', label: 'Final JSON' },
    { id: 'draft', label: 'Draft JSON' },
    { id: 'errors', label: 'Validation Errors' },
    { id: 'audit', label: 'Review Audit' },
    { id: 'representation', label: 'DocumentRepresentation' },
    { id: 'derived', label: 'DerivedText' },
  ] as const;

  doc = signal<DocumentDetailResponse | null>(null);
  loading = signal(true);
  activeTab = signal<string>('events');
  reprJson = signal<string | null>(null);
  derivedText = signal<string | null>(null);
  sourceUrl = signal('');

  ngOnInit(): void {
    this.route.paramMap.subscribe((params) => {
      const id = params.get('docId') ?? '';
      if (!id) return;
      this.sourceUrl.set(this.api.getSourceUrl(id));
      this.loading.set(true);
      this.api.getDocument(id).subscribe({
        next: (d) => {
          this.doc.set(d);
          this.loading.set(false);
        },
        error: () => this.loading.set(false),
      });
    });
  }

  selectTab(tabId: string): void {
    this.activeTab.set(tabId);
    const id = this.doc()?.docId;
    if (!id) return;
    if (tabId === 'representation' && this.reprJson() === null) {
      this.api.getRepresentation(id).subscribe({
        next: (r) => this.reprJson.set(JSON.stringify(r, null, 2)),
        error: () => this.reprJson.set('(DocumentRepresentation not available yet)'),
      });
    }
    if (tabId === 'derived' && this.derivedText() === null) {
      this.api.getDerivedText(id).subscribe({
        next: (t) => this.derivedText.set(t),
        error: () => this.derivedText.set('(DerivedText not available yet)'),
      });
    }
  }
}
