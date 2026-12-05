import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { forkJoin } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import {
  AutoApprovalAuditCandidate,
  AutoApprovalAuditSampleResponse,
  MetricsFieldsResponse,
  MetricsOverviewResponse,
  MetricsQualityResponse,
} from '../../core/models/document.model';

@Component({
  selector: 'app-metrics-dashboard',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <div class="page-header">
      <div>
        <h2>Metrics & Quality Baseline</h2>
        <p class="subtitle">
          Pipeline throughput, Auto-Approval Coverage (historical <code>auto_approved_at</code>), Precision with 95% Wilson CI, and Field-Level Accuracy.
        </p>
      </div>
      <button class="btn" (click)="refresh()" [disabled]="loading()">↻ Refresh</button>
    </div>

    <!-- Filter Bar -->
    <div class="card filter-card">
      <div class="filter-row">
        <label class="field-label">
          From (UTC):
          <input type="date" [ngModel]="fromDate()" (ngModelChange)="fromDate.set($event)" />
        </label>
        <label class="field-label">
          To (UTC):
          <input type="date" [ngModel]="toDate()" (ngModelChange)="toDate.set($event)" />
        </label>
        <label class="field-label">
          Target Schema:
          <input type="text" placeholder="ALL (e.g. SI_V1)" [ngModel]="targetSchema()" (ngModelChange)="targetSchema.set($event)" />
        </label>
        <button class="btn btn-primary" (click)="refresh()" [disabled]="loading()">Apply Filter</button>
        <button class="btn" (click)="clearFilters()" [disabled]="loading()">Reset</button>
      </div>
    </div>

    @if (loading()) {
      <div class="card empty-state">Loading metrics...</div>
    } @else if (overview(); as ov) {
      <!-- KPI Overview Cards -->
      <div class="kpi-grid">
        <div class="card kpi-card">
          <div class="kpi-label">Ingestion Count</div>
          <div class="kpi-value">{{ ov.ingestionCount }}</div>
          <div class="kpi-sub">Failed: {{ ov.processingFailedCount }} · Rejected: {{ ov.rejectedCount }}</div>
        </div>
        <div class="card kpi-card">
          <div class="kpi-label">Parse Success Rate</div>
          <div class="kpi-value">{{ fmtPct(ov.parseSuccessRate) }}</div>
          <div class="kpi-sub">{{ ov.parseSuccessCount }} / {{ ov.parseAttemptCount }} attempts</div>
        </div>
        <div class="card kpi-card">
          <div class="kpi-label">Extraction Success Rate</div>
          <div class="kpi-value">{{ fmtPct(ov.extractionSuccessRate) }}</div>
          <div class="kpi-sub">{{ ov.extractionSuccessCount }} / {{ ov.extractionAttemptCount }} attempts</div>
        </div>
        <div class="card kpi-card accent">
          <div class="kpi-label">Auto-Approval Coverage</div>
          <div class="kpi-value">{{ fmtPct(ov.autoApprovalCoverage) }}</div>
          <div class="kpi-sub">{{ ov.autoApprovedCount }} / {{ ov.decidedDocumentCount }} decided</div>
        </div>
        <div class="card kpi-card">
          <div class="kpi-label">Human Review Rate</div>
          <div class="kpi-value">{{ fmtPct(ov.humanReviewRate) }}</div>
          <div class="kpi-sub">Pending: {{ ov.pendingReviewCount }} · Approved: {{ ov.humanApprovedCount }}</div>
        </div>
        <div class="card kpi-card">
          <div class="kpi-label">Dispatch Success Rate</div>
          <div class="kpi-value">{{ fmtPct(ov.dispatchSuccessRate) }}</div>
          <div class="kpi-sub">
            Sent: {{ ov.dispatchSuccessCount }} / {{ ov.dispatchAttemptCount }}
            @if (ov.dispatchDeadLetterCount > 0) {
              · <span class="danger-text">DLQ: {{ ov.dispatchDeadLetterCount }}</span>
            }
          </div>
        </div>
      </div>

      <!-- Quality & Precision Section -->
      @if (quality(); as q) {
        <div class="quality-grid">
          <div class="card section-card">
            <div class="section-head">
              <h3>Auto-Approval Precision (95% Wilson CI)</h3>
              <span
                class="badge"
                [class.badge-warn]="q.precisionSampleStatus === 'INSUFFICIENT_SAMPLE'"
                [class.badge-ok]="q.precisionSampleStatus === 'SUFFICIENT'"
              >
                {{ q.precisionSampleStatus === 'INSUFFICIENT_SAMPLE' ? '樣本不足 (Insufficient Sample)' : '樣本充足 (Sufficient)' }}
              </span>
            </div>
            <div class="big-stat-row">
              <div class="big-stat">{{ fmtPct(q.autoApprovalPrecision) }}</div>
              @if (q.precisionWilsonLower95 != null && q.precisionWilsonUpper95 != null) {
                <div class="ci-pill">
                  95% Wilson CI: [{{ fmtPct(q.precisionWilsonLower95) }}, {{ fmtPct(q.precisionWilsonUpper95) }}]
                </div>
              }
            </div>
            <div class="stat-meta">
              Audited: <strong>{{ q.autoApprovalSampleAuditedCount }}</strong> / {{ q.autoApprovedTotalCount }} auto-approved
              (Pass: {{ q.autoApprovalAuditPassCount }}, Fail: {{ q.autoApprovalAuditFailCount }})
            </div>
            <p class="note-box">{{ q.precisionNote }}</p>
          </div>

          <div class="card section-card">
            <div class="section-head">
              <h3>Exact Match & Evidence Validity</h3>
            </div>
            <div class="split-stats">
              <div>
                <div class="kpi-label">Normalized Exact Match</div>
                <div class="big-stat">{{ fmtPct(q.exactMatchRate) }}</div>
                <div class="stat-meta">{{ q.exactMatchCount }} / {{ q.exactMatchEvaluatedCount }} docs</div>
                <div class="stat-meta">Human-reviewed subset: {{ fmtPct(q.humanReviewedExactMatchRate) }} ({{ q.humanReviewedExactMatchCount }}/{{ q.humanReviewedEvaluatedCount }})</div>
              </div>
              <div>
                <div class="kpi-label">Evidence Validity Rate</div>
                <div class="big-stat">{{ fmtPct(q.evidenceValidityRate) }}</div>
                <div class="stat-meta">{{ q.evidenceValidFieldCount }} / {{ q.evidenceEvaluatedFieldCount }} PRESENT fields</div>
              </div>
            </div>
            <p class="note-box">{{ q.exactMatchPopulationNote }}</p>
          </div>
        </div>
      }

      <!-- Field-Level Accuracy Table -->
      @if (fields(); as f) {
        <div class="card section-card">
          <div class="section-head">
            <h3>Field-Level Accuracy (SI_V1)</h3>
            <span class="stat-meta">Evaluated Ground-Truth Documents: <strong>{{ f.evaluatedDocumentCount }}</strong></span>
          </div>
          <table class="data-table">
            <thead>
              <tr>
                <th>Field</th>
                <th>Evaluated</th>
                <th>Matched</th>
                <th>Accuracy</th>
                <th>Validation Issues</th>
                <th>Top Error Codes</th>
              </tr>
            </thead>
            <tbody>
              @for (item of f.fields; track item.fieldName) {
                <tr>
                  <td class="mono"><strong>{{ item.fieldName }}</strong></td>
                  <td class="mono">{{ item.evaluatedCount }}</td>
                  <td class="mono">{{ item.matchedCount }}</td>
                  <td>
                    <div class="acc-cell">
                      <span class="mono">{{ fmtPct(item.accuracyRate) }}</span>
                      @if (item.accuracyRate != null) {
                        <div class="acc-bar-bg">
                          <div class="acc-bar-fill" [style.width.%]="item.accuracyRate * 100"></div>
                        </div>
                      }
                    </div>
                  </td>
                  <td class="mono">{{ item.validationIssueCount }}</td>
                  <td class="mono small-codes">{{ item.topErrorCodes.length ? item.topErrorCodes.join(', ') : '—' }}</td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }

      <!-- Auto-Approval Sampling Audit Panel -->
      @if (auditSample(); as sample) {
        <div class="card section-card">
          <div class="section-head">
            <div>
              <h3>Auto-Approval Sampling Audit (5% Sample Target)</h3>
              <div class="stat-meta">
                Total Auto-Approved: {{ sample.totalAutoApprovedCount }} ·
                Target Samples: {{ sample.targetSampleCount }} ·
                Audited: {{ sample.auditedCount }} ·
                Pending Target: {{ sample.pendingAuditCount }}
              </div>
            </div>
            <label class="field-label">
              Auditor:
              <input type="text" [ngModel]="auditorName()" (ngModelChange)="auditorName.set($event)" />
            </label>
          </div>

          @if (auditMsg()) {
            <div class="action-banner">{{ auditMsg() }}</div>
          }

          @if (sample.candidates.length === 0) {
            <div class="empty-state">No auto-approved documents yet. Once documents pass automatic validation, sampling candidates appear here.</div>
          } @else {
            <table class="data-table">
              <thead>
                <tr>
                  <th>Doc ID</th>
                  <th>Filename</th>
                  <th>Model / Prompt</th>
                  <th>Auto-Approved At</th>
                  <th>Audit Verdict</th>
                  <th>Action</th>
                </tr>
              </thead>
              <tbody>
                @for (c of sample.candidates; track c.docId) {
                  <tr>
                    <td class="mono">
                      <a [routerLink]="['/documents', c.docId]"><strong>{{ c.docId }}</strong></a>
                    </td>
                    <td>{{ c.originalFilename || '—' }}</td>
                    <td class="mono small-codes">{{ c.modelName || '—' }} / {{ c.promptVersion || '—' }}</td>
                    <td class="mono">{{ c.autoApprovedAt | date:'yyyy-MM-dd HH:mm' }}</td>
                    <td>
                      @if (c.isAudited) {
                        <span class="badge" [class.badge-ok]="c.auditVerdict === 'PASS'" [class.badge-fail]="c.auditVerdict === 'FAIL'">
                          {{ c.auditVerdict }}
                        </span>
                        <div class="stat-meta">{{ c.auditedBy }} · {{ c.auditNote || '' }}</div>
                      } @else {
                        <span class="badge badge-warn">UNAUDITED</span>
                      }
                    </td>
                    <td>
                      <div class="action-row">
                        <a class="btn btn-sm" [routerLink]="['/documents', c.docId]">Inspect</a>
                        <button class="btn btn-sm btn-success" (click)="submitAudit(c, true)" [disabled]="busy()">
                          ✓ Pass
                        </button>
                        <button class="btn btn-sm btn-danger" (click)="submitAudit(c, false)" [disabled]="busy()">
                          ✗ Flag Error
                        </button>
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      }
    }
  `,
  styles: [`
    .page-header { display: flex; justify-content: space-between; align-items: center; margin-bottom: 14px; }
    .page-header h2 { margin: 0; font-size: 20px; }
    .subtitle { margin: 2px 0 0; color: var(--text-secondary); font-size: 13px; }
    .filter-card { padding: 12px 16px; margin-bottom: 14px; }
    .filter-row { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; }
    .field-label { display: flex; align-items: center; gap: 6px; font-size: 12px; color: var(--text-secondary); }
    .field-label input { padding: 5px 8px; border: 1px solid var(--border-strong); border-radius: 5px; font-size: 12px; }
    .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(190px, 1fr)); gap: 12px; margin-bottom: 14px; }
    .kpi-card { padding: 14px 16px; }
    .kpi-card.accent { border-left: 4px solid var(--accent); }
    .kpi-label { font-size: 12px; color: var(--text-secondary); font-weight: 600; text-transform: uppercase; letter-spacing: 0.03em; }
    .kpi-value { font-size: 26px; font-weight: 700; margin: 4px 0; color: var(--text-primary); }
    .kpi-sub { font-size: 12px; color: var(--text-muted); }
    .danger-text { color: var(--danger); font-weight: 600; }
    .quality-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(360px, 1fr)); gap: 14px; margin-bottom: 14px; }
    .section-card { padding: 16px; margin-bottom: 14px; overflow-x: auto; }
    .section-head { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 8px; margin-bottom: 12px; }
    .section-head h3 { margin: 0; font-size: 15px; }
    .big-stat-row { display: flex; align-items: baseline; gap: 12px; flex-wrap: wrap; margin-bottom: 6px; }
    .big-stat { font-size: 28px; font-weight: 700; }
    .ci-pill { font-size: 12px; background: var(--bg-subtle); border: 1px solid var(--border); padding: 3px 8px; border-radius: 6px; font-family: ui-monospace, monospace; }
    .split-stats { display: grid; grid-template-columns: 1fr 1fr; gap: 16px; margin-bottom: 8px; }
    .stat-meta { font-size: 12px; color: var(--text-secondary); }
    .note-box { margin: 10px 0 0; padding: 8px 10px; background: var(--bg-subtle); border-left: 3px solid var(--border-strong); font-size: 12px; color: var(--text-secondary); border-radius: 4px; }
    .badge-warn { background: var(--warning-soft); color: var(--warning); }
    .badge-ok { background: var(--success-soft); color: var(--success); }
    .badge-fail { background: var(--danger-soft); color: var(--danger); }
    .data-table { width: 100%; border-collapse: collapse; font-size: 13px; }
    .data-table th, .data-table td { padding: 9px 10px; border-bottom: 1px solid var(--border); text-align: left; vertical-align: middle; }
    .data-table th { background: var(--bg-subtle); color: var(--text-secondary); font-size: 12px; }
    .acc-cell { display: flex; align-items: center; gap: 8px; }
    .acc-bar-bg { width: 90px; height: 8px; background: #e2e8f0; border-radius: 4px; overflow: hidden; }
    .acc-bar-fill { height: 100%; background: var(--success); }
    .small-codes { font-size: 11px; color: var(--text-secondary); }
    .action-row { display: flex; gap: 6px; flex-wrap: wrap; }
    .action-banner { background: var(--accent-soft); color: var(--accent); border: 1px solid #bfdbfe; border-radius: 6px; padding: 8px 12px; margin-bottom: 10px; font-size: 12px; font-weight: 500; }
    .empty-state { padding: 30px; text-align: center; color: var(--text-secondary); }
  `],
})
export class MetricsDashboardComponent implements OnInit {
  private readonly api = inject(ApiService);

  fromDate = signal('');
  toDate = signal('');
  targetSchema = signal('');
  auditorName = signal('auditor_local');

  loading = signal(true);
  busy = signal(false);
  auditMsg = signal<string | null>(null);

  overview = signal<MetricsOverviewResponse | null>(null);
  quality = signal<MetricsQualityResponse | null>(null);
  fields = signal<MetricsFieldsResponse | null>(null);
  auditSample = signal<AutoApprovalAuditSampleResponse | null>(null);

  ngOnInit(): void {
    this.refresh();
  }

  refresh(): void {
    this.loading.set(true);
    const filters = {
      from: this.fromDate() ? `${this.fromDate()}T00:00:00Z` : undefined,
      to: this.toDate() ? `${this.toDate()}T23:59:59Z` : undefined,
      targetSchema: this.targetSchema().trim() || undefined,
    };

    forkJoin({
      overview: this.api.getMetricsOverview(filters),
      quality: this.api.getMetricsQuality(filters),
      fields: this.api.getMetricsFields(filters),
      sample: this.api.getAutoApprovalAuditSample(0.05, 20, filters.targetSchema),
    }).subscribe({
      next: (res) => {
        this.overview.set(res.overview);
        this.quality.set(res.quality);
        this.fields.set(res.fields);
        this.auditSample.set(res.sample);
        this.loading.set(false);
      },
      error: () => {
        this.loading.set(false);
      },
    });
  }

  clearFilters(): void {
    this.fromDate.set('');
    this.toDate.set('');
    this.targetSchema.set('');
    this.refresh();
  }

  submitAudit(candidate: AutoApprovalAuditCandidate, isCorrect: boolean): void {
    let note = isCorrect ? 'Verified correct on sampling audit' : '';
    let incorrectFields: string[] = [];

    if (!isCorrect) {
      const fieldsInput = window.prompt(
        `Enter incorrect field names for ${candidate.docId} (comma-separated, e.g. bookingNo,containers):`,
        'containers'
      );
      if (fieldsInput === null) return;
      incorrectFields = fieldsInput
        .split(',')
        .map((s) => s.trim())
        .filter(Boolean);

      const noteInput = window.prompt('Audit error note (optional):', 'Auto-approval error found during QA audit');
      if (noteInput === null) return;
      note = noteInput;
    }

    this.busy.set(true);
    this.api
      .submitAutoApprovalAudit(candidate.docId, {
        isCorrect,
        reviewer: this.auditorName().trim() || 'auditor_local',
        incorrectFields,
        note,
      })
      .subscribe({
        next: (res) => {
          this.busy.set(false);
          this.auditMsg.set(`Recorded ${res.verdict} audit for ${candidate.docId} by ${res.reviewer}.`);
          this.refresh();
        },
        error: (err) => {
          this.busy.set(false);
          this.auditMsg.set(`Audit failed: ${err?.error?.error || err.message}`);
        },
      });
  }

  fmtPct(value: number | null | undefined): string {
    if (value === null || value === undefined) return '—';
    return `${(value * 100).toFixed(1)}%`;
  }
}
