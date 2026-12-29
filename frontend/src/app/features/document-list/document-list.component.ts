import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import { DocumentSummary, SchemaSummaryItem } from '../../core/models/document.model';

@Component({
  selector: 'app-document-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <div class="page-header">
      <div>
        <h2>Documents</h2>
        <p class="subtitle">Upload documents across registered schemas and track extraction lifecycle status.</p>
      </div>
      <button class="btn" (click)="refresh()" [disabled]="loading()">↻ Refresh</button>
    </div>

    <!-- Upload Card -->
    <div class="card upload-bar">
      <div class="upload-fields">
        <input type="file" accept=".pdf,.docx,.eml,.msg,.png,.jpg,.jpeg" (change)="onFileSelected($event)" />
        <label class="inline-field">
          Schema:
          <select [ngModel]="targetSchema()" (ngModelChange)="onUploadSchemaChange($event)">
            <option value="AUTO">AUTO (Auto Classify)</option>
            @for (sch of schemas(); track sch.targetSchema) {
              <option [value]="sch.targetSchema">
                {{ sch.targetSchema }} ({{ sch.displayName }})
              </option>
            }
          </select>
        </label>
        <label class="inline-field">
          Idempotency-Key:
          <input type="text" placeholder="(optional)" [ngModel]="idempotencyKey()" (ngModelChange)="idempotencyKey.set($event)" />
        </label>
        <button class="btn btn-primary" (click)="upload()" [disabled]="!selectedFile() || busy()">
          ⬆ Upload Document
        </button>
      </div>
      @if (statusMsg()) {
        <div class="status-msg">{{ statusMsg() }}</div>
      }
    </div>

    <!-- Schema & Status Filter Bar -->
    <div class="filter-bar">
      <label class="inline-field schema-filter">
        Filter Schema:
        <select [ngModel]="selectedSchemaFilter()" (ngModelChange)="setSchemaFilter($event)">
          <option value="">ALL SCHEMAS</option>
          @for (sch of schemas(); track sch.targetSchema) {
            <option [value]="sch.targetSchema">{{ sch.targetSchema }}</option>
          }
        </select>
      </label>

      @for (st of statusFilters; track st) {
        <button
          class="filter-pill"
          [class.active]="selectedStatus() === st"
          (click)="setStatusFilter(st)"
        >
          {{ st || 'ALL' }}
        </button>
      }
    </div>

    <!-- Documents Table -->
    <div class="card table-card">
      @if (loading()) {
        <div class="empty-state">Loading documents...</div>
      } @else if (documents().length === 0) {
        <div class="empty-state">No documents match the current filter.</div>
      } @else {
        <table class="data-table">
          <thead>
            <tr>
              <th>Doc ID</th>
              <th>Filename</th>
              <th>Source</th>
              <th>Schema</th>
              <th>Status</th>
              <th>Received</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (doc of documents(); track doc.docId) {
              <tr>
                <td class="mono">
                  <a [routerLink]="['/documents', doc.docId]"><strong>{{ doc.docId }}</strong></a>
                  @if (doc.parentDocId) {
                    <div class="parent-ref">Parent: {{ doc.parentDocId }}</div>
                  }
                </td>
                <td>{{ doc.originalFilename || '—' }}</td>
                <td><span class="chip">{{ doc.sourceType }}</span></td>
                <td class="mono">{{ doc.targetSchema }} v{{ doc.schemaVersion }}</td>
                <td>
                  <span class="badge badge-status-{{ doc.status }}">{{ doc.status }}</span>
                  @if (doc.processingError) {
                    <div class="err-hint">{{ doc.processingError }}</div>
                  }
                </td>
                <td>{{ doc.receivedAt | date:'yyyy-MM-dd HH:mm' }}</td>
                <td>
                  <div class="action-row">
                    @if (doc.status === 'RECEIVED') {
                      <button class="btn btn-sm" (click)="runAction('parse', doc.docId)" [disabled]="busy()">Parse</button>
                    }
                    @if (doc.status === 'PARSED' && doc.targetSchema === 'AUTO') {
                      <button class="btn btn-sm btn-primary" (click)="runAction('classify', doc.docId)" [disabled]="busy()">Classify</button>
                    }
                    @if (doc.status === 'PARSED' && doc.targetSchema !== 'AUTO') {
                      <button class="btn btn-sm" (click)="runAction('extract', doc.docId)" [disabled]="busy()">Extract (LLM)</button>
                    }
                    @if (doc.status === 'EXTRACTED') {
                      <button class="btn btn-sm btn-primary" (click)="runAction('validate', doc.docId)" [disabled]="busy()">Validate</button>
                    }
                    @if (doc.status === 'PENDING_REVIEW') {
                      <a class="btn btn-sm btn-primary" [routerLink]="['/reviews', doc.docId]">Review →</a>
                    }
                    @if (doc.status === 'PROCESSING_FAILED') {
                      <button class="btn btn-sm btn-danger" (click)="runAction('retry', doc.docId)" [disabled]="busy()">Retry</button>
                    }
                    <a class="btn btn-sm" [routerLink]="['/results', doc.docId]">Table View</a>
                    <a class="btn btn-sm" [routerLink]="['/documents', doc.docId]">Details</a>
                  </div>
                </td>
              </tr>
            }
          </tbody>
        </table>
      }
    </div>
  `,
  styles: [`
    .page-header { display: flex; justify-content: space-between; align-items: center; margin-bottom: 14px; }
    .page-header h2 { margin: 0; font-size: 20px; }
    .subtitle { margin: 2px 0 0; color: var(--text-secondary); font-size: 13px; }
    .upload-bar { padding: 12px 16px; margin-bottom: 12px; }
    .upload-fields { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; }
    .inline-field { display: flex; align-items: center; gap: 6px; font-size: 12px; color: var(--text-secondary); }
    .inline-field input, .inline-field select { padding: 5px 8px; border: 1px solid var(--border-strong); border-radius: 5px; font-size: 12px; background: #fff; }
    .inline-field input { width: 130px; }
    .status-msg { margin-top: 8px; font-size: 12px; color: var(--accent); font-weight: 500; }
    .filter-bar { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; margin-bottom: 12px; }
    .schema-filter { margin-right: 8px; }
    .filter-pill { padding: 5px 12px; border-radius: 999px; border: 1px solid var(--border-strong); background: #fff; font-size: 12px; color: var(--text-secondary); }
    .filter-pill.active { background: var(--accent); border-color: var(--accent); color: #fff; font-weight: 600; }
    .table-card { overflow-x: auto; }
    .data-table { width: 100%; border-collapse: collapse; font-size: 13px; }
    .data-table th, .data-table td { padding: 10px 12px; border-bottom: 1px solid var(--border); text-align: left; vertical-align: middle; }
    .data-table th { background: var(--bg-subtle); font-weight: 600; color: var(--text-secondary); font-size: 12px; }
    .chip { background: var(--bg-subtle); border: 1px solid var(--border); padding: 2px 6px; border-radius: 4px; font-size: 11px; }
    .parent-ref { font-size: 11px; color: var(--text-muted); }
    .err-hint { font-size: 11px; color: var(--danger); max-width: 240px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; margin-top: 2px; }
    .action-row { display: flex; gap: 6px; flex-wrap: wrap; }
    .empty-state { padding: 36px; text-align: center; color: var(--text-secondary); }
  `],
})
export class DocumentListComponent implements OnInit {
  private readonly api = inject(ApiService);

  readonly statusFilters = [
    '',
    'PENDING_REVIEW',
    'DISPATCH_PENDING',
    'DISPATCHED',
    'AUTO_APPROVED',
    'HUMAN_APPROVED',
    'EXTRACTED',
    'PARSED',
    'RECEIVED',
    'PROCESSING_FAILED',
    'REJECTED',
    'SKIPPED',
  ];

  schemas = signal<SchemaSummaryItem[]>([
    {
      targetSchema: 'SI_V1',
      schemaVersion: '1.0',
      displayName: 'Shipping Instruction (SI)',
      maturity: 'STABLE',
      enabled: true,
      headerFieldCount: 7,
      childGroupCount: 1,
    },
  ]);

  documents = signal<DocumentSummary[]>([]);
  loading = signal(true);
  busy = signal(false);
  selectedStatus = signal('');
  selectedSchemaFilter = signal('');
  selectedFile = signal<File | null>(null);
  targetSchema = signal('SI_V1');
  schemaVersion = signal('1.0');
  idempotencyKey = signal('');
  statusMsg = signal<string | null>(null);

  ngOnInit(): void {
    this.loadSchemas();
    this.refresh();
  }

  loadSchemas(): void {
    this.api.listSchemas(false).subscribe({
      next: (res) => {
        if (res?.schemas?.length) {
          this.schemas.set(res.schemas);
          const current = res.schemas.find((s) => s.targetSchema === this.targetSchema()) ?? res.schemas[0];
          this.targetSchema.set(current.targetSchema);
          this.schemaVersion.set(current.schemaVersion || '1.0');
        }
      },
      error: () => {
        // Keep default SI_V1 option if schemas API is temporarily unreachable
      },
    });
  }

  onUploadSchemaChange(schemaKey: string): void {
    this.targetSchema.set(schemaKey);
    const matched = this.schemas().find((s) => s.targetSchema === schemaKey);
    this.schemaVersion.set(matched?.schemaVersion || '1.0');
  }

  refresh(): void {
    this.loading.set(true);
    this.api
      .listDocuments({
        status: this.selectedStatus() || undefined,
        targetSchema: this.selectedSchemaFilter() || undefined,
        page: 1,
        pageSize: 50,
      })
      .subscribe({
        next: (res) => {
          this.documents.set(res.items ?? []);
          this.loading.set(false);
        },
        error: () => this.loading.set(false),
      });
  }

  setStatusFilter(status: string): void {
    this.selectedStatus.set(status);
    this.refresh();
  }

  setSchemaFilter(schema: string): void {
    this.selectedSchemaFilter.set(schema);
    this.refresh();
  }

  onFileSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    this.selectedFile.set(input.files?.[0] ?? null);
  }

  upload(): void {
    const file = this.selectedFile();
    if (!file) return;
    this.busy.set(true);
    this.statusMsg.set(`Uploading ${file.name}...`);
    this.api
      .uploadDocument(file, this.targetSchema(), this.schemaVersion(), this.idempotencyKey())
      .subscribe({
        next: (res) => {
          this.busy.set(false);
          this.statusMsg.set(
            res.isDuplicate
              ? `Duplicate detected (idempotency hit): ${res.docId}`
              : `Uploaded successfully: ${res.docId} (${res.status})`
          );
          this.idempotencyKey.set('');
          this.refresh();
        },
        error: (err) => {
          this.busy.set(false);
          this.statusMsg.set(`Upload failed: ${err?.error?.error || err.message}`);
        },
      });
  }

  runAction(action: 'parse' | 'classify' | 'extract' | 'validate' | 'retry', docId: string): void {
    this.busy.set(true);
    this.statusMsg.set(`Running ${action.toUpperCase()} on ${docId}... (LLM inference may take ~45s)`);

    const obs =
      action === 'parse'
        ? this.api.parseDocument(docId)
        : action === 'classify'
          ? this.api.classifyDocument(docId)
          : action === 'extract'
            ? this.api.extractDocument(docId)
            : action === 'validate'
              ? this.api.validateDocument(docId)
              : this.api.retryDocument(docId);

    obs.subscribe({
      next: (res) => {
        this.busy.set(false);
        this.statusMsg.set(`${action.toUpperCase()} completed for ${docId} → ${res?.status || 'OK'}`);
        this.refresh();
      },
      error: (err) => {
        this.busy.set(false);
        this.statusMsg.set(`${action.toUpperCase()} failed: ${err?.error?.error || err.message}`);
        this.refresh();
      },
    });
  }
}
