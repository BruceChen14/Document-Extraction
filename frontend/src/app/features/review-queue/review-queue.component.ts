import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import { ReviewQueueItem } from '../../core/models/document.model';

@Component({
  selector: 'app-review-queue',
  standalone: true,
  imports: [CommonModule, RouterLink],
  template: `
    <div class="page-header">
      <div>
        <h2>Human Review Queue</h2>
        <p class="subtitle">Documents requiring human verification before downstream dispatch.</p>
      </div>
      <button class="btn" (click)="refresh()" [disabled]="loading()">↻ Refresh</button>
    </div>

    @if (error()) {
      <div class="error-banner">⚠ {{ error() }}</div>
    }

    <div class="card table-card">
      @if (loading()) {
        <div class="empty-state">Loading review queue...</div>
      } @else if (items().length === 0) {
        <div class="empty-state">
          <p><strong>✓ Review queue is empty.</strong></p>
          <p>Upload and process documents in <a routerLink="/documents">Documents</a> to populate the queue.</p>
        </div>
      } @else {
        <table class="data-table">
          <thead>
            <tr>
              <th>Doc ID</th>
              <th>Filename</th>
              <th>Source</th>
              <th>Schema</th>
              <th>Errors</th>
              <th>Error Summary</th>
              <th>Received</th>
              <th>Action</th>
            </tr>
          </thead>
          <tbody>
            @for (item of items(); track item.docId) {
              <tr>
                <td class="mono"><strong>{{ item.docId }}</strong></td>
                <td>{{ item.originalFilename || '—' }}</td>
                <td><span class="chip">{{ item.sourceType }}</span></td>
                <td class="mono">{{ item.targetSchema }} v{{ item.schemaVersion }}</td>
                <td>
                  <span class="err-count">⚠ {{ item.blockingErrorCount }} blocking</span>
                  @if (item.warningCount > 0) {
                    <span class="warn-count">{{ item.warningCount }} warn</span>
                  }
                </td>
                <td>
                  <div class="summary-list">
                    @for (e of item.errorSummary; track e) {
                      <span class="summary-chip mono">{{ e }}</span>
                    }
                  </div>
                </td>
                <td>{{ item.receivedAt | date:'yyyy-MM-dd HH:mm' }}</td>
                <td>
                  <a class="btn btn-sm btn-primary" [routerLink]="['/reviews', item.docId]">Open Review →</a>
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
    .error-banner { padding: 10px 14px; background: var(--danger-soft); color: var(--danger); border-radius: 6px; margin-bottom: 12px; }
    .table-card { overflow-x: auto; }
    .data-table { width: 100%; border-collapse: collapse; font-size: 13px; }
    .data-table th, .data-table td { padding: 10px 12px; border-bottom: 1px solid var(--border); text-align: left; vertical-align: middle; }
    .data-table th { background: var(--bg-subtle); font-weight: 600; color: var(--text-secondary); font-size: 12px; }
    .chip { background: var(--bg-subtle); border: 1px solid var(--border); padding: 2px 6px; border-radius: 4px; font-size: 11px; }
    .err-count { color: var(--danger); font-weight: 600; margin-right: 6px; }
    .warn-count { color: var(--warning); font-weight: 600; font-size: 12px; }
    .summary-list { display: flex; flex-wrap: wrap; gap: 4px; }
    .summary-chip { font-size: 11px; background: var(--danger-soft); color: var(--danger); padding: 1px 6px; border-radius: 4px; }
    .empty-state { padding: 40px; text-align: center; color: var(--text-secondary); }
  `],
})
export class ReviewQueueComponent implements OnInit {
  private readonly api = inject(ApiService);
  items = signal<ReviewQueueItem[]>([]);
  loading = signal(true);
  error = signal<string | null>(null);

  ngOnInit(): void {
    this.refresh();
  }

  refresh(): void {
    this.loading.set(true);
    this.error.set(null);
    this.api.getReviewQueue().subscribe({
      next: (data) => {
        this.items.set(data);
        this.loading.set(false);
      },
      error: (err) => {
        this.loading.set(false);
        this.error.set(err?.message || 'Failed to load review queue.');
      },
    });
  }
}
