import { Component, OnInit, computed, effect, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import { ApiConfigService } from '../../core/services/api-config.service';
import {
  DryRunTableExtractionResponse,
  ExtractionResultSummary,
  ModelProfileDto,
  SchemaSummaryItem,
  TableCell,
  TableCellEvidence,
  TableColumnDef,
  TableDrivenExtractionResult,
  TableResultSection,
  TableRow,
} from '../../core/models/document.model';
import { EmailViewerComponent } from '../review-workspace/components/email-viewer/email-viewer.component';
import { StructuredBlockViewerComponent } from '../review-workspace/components/structured-block-viewer/structured-block-viewer.component';
import { PdfViewerComponent } from '../review-workspace/components/pdf-viewer/pdf-viewer.component';

export type ResultViewMode = 'model' | 'final' | 'db' | 'dryrun';

@Component({
  selector: 'app-extraction-results',
  standalone: true,
  imports: [
    CommonModule,
    FormsModule,
    RouterLink,
    EmailViewerComponent,
    StructuredBlockViewerComponent,
    PdfViewerComponent,
  ],
  templateUrl: './extraction-results.component.html',
  styleUrl: './extraction-results.component.css',
})
export class ExtractionResultsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly apiConfig = inject(ApiConfigService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);

  readonly statusOptions = [
    '',
    'DISPATCHED',
    'PENDING_REVIEW',
    'EXTRACTED',
    'HUMAN_APPROVED',
    'AUTO_APPROVED',
    'PARSED',
    'REJECTED',
    'PROCESSING_FAILED',
  ];

  // Filters & Master List
  schemas = signal<SchemaSummaryItem[]>([]);
  allModels = signal<ModelProfileDto[]>([]);
  selectedSchema = signal('');
  selectedStatus = signal('');
  selectedModelFilter = signal('');
  searchQuery = signal('');
  onlyWithResults = signal(true);

  listLoading = signal(true);
  listError = signal<string | null>(null);
  totalCount = signal(0);
  results = signal<ExtractionResultSummary[]>([]);

  // Active Document Detail
  selectedDocId = signal<string | null>(null);
  detailLoading = signal(false);
  detailError = signal<string | null>(null);
  detail = signal<TableDrivenExtractionResult | null>(null);

  // View controls
  viewMode = signal<ResultViewMode>('model');
  showAllDdlColumns = signal(false);
  hideEmptyColumns = signal(true);
  showEvidence = signal(true);
  childLayout = signal<'grid' | 'cards'>('grid');
  showSourcePane = signal(false);
  expandedDdlTables = signal<Record<string, boolean>>({});
  showExecutions = signal(true);

  // Source preview highlighting
  highlightedBlockIds = signal<string[]>([]);
  focusBlockRequest = signal<{ blockId: string; nonce: number } | null>(null);
  private focusNonce = 0;

  // Live Dry-Run state
  selectedDryRunProfile = signal('');
  dryRunning = signal(false);
  dryRunResult = signal<DryRunTableExtractionResponse | null>(null);
  dryRunError = signal<string | null>(null);

  // Quick offline reconnect input
  quickBackendUrl = signal('');
  copyToast = signal<string | null>(null);

  applicableModelsForDoc = computed<ModelProfileDto[]>(() => {
    const doc = this.detail();
    const profiles = this.allModels().filter((m) =>
      m.applicableTasks.includes('shipping.document.extract')
    );
    if (!doc) return profiles;
    return profiles.filter(
      (m) =>
        m.applicableSchemas.includes('*') ||
        m.applicableSchemas.includes(doc.targetSchema)
    );
  });

  activeTables = computed<TableResultSection[]>(() => {
    if (this.viewMode() === 'dryrun' && this.dryRunResult()) {
      return this.dryRunResult()!.tables;
    }
    return this.detail()?.tables ?? [];
  });

  activePdfUrl = computed(() => {
    const id = this.selectedDocId();
    return id ? this.api.getSourceUrl(id) : '';
  });

  isEmailSource = computed(() => this.detail()?.sourceType === 'EMAIL');
  isDocxSource = computed(() => this.detail()?.sourceType === 'DOCX');

  totalChangedCells = computed(() => {
    const d = this.detail();
    if (!d) return 0;
    let count = 0;
    for (const tbl of d.tables) {
      for (const row of tbl.finalRows) {
        for (const cell of Object.values(row.cells)) {
          if (cell.changedFromModel) count++;
        }
      }
    }
    return count;
  });

  dryRunTestedModels = computed<string[]>(() => {
    const execs = this.detail()?.taskExecutions ?? [];
    const seen = new Set<string>();
    for (const ex of execs) {
      if (ex.status === 'SUCCEEDED' && (ex.modelProfileId || ex.modelName)) {
        seen.add(ex.modelProfileId || ex.modelName!);
      }
    }
    return [...seen];
  });

  private initialized = false;

  constructor() {
    effect(() => {
      const ver = this.apiConfig.connectionVersion();
      if (this.initialized && ver > 0) {
        this.quickBackendUrl.set(this.apiConfig.displayOrigin());
        this.loadReferenceData();
        this.loadList(true);
      }
    });
  }

  ngOnInit(): void {
    this.initialized = true;
    this.quickBackendUrl.set(
      this.apiConfig.apiBaseUrl() === '/api'
        ? 'http://127.0.0.1:5106'
        : this.apiConfig.displayOrigin()
    );

    this.loadReferenceData();

    this.route.paramMap.subscribe((params) => {
      const routeDocId = params.get('docId');
      if (routeDocId && routeDocId !== this.selectedDocId()) {
        this.selectedDocId.set(routeDocId);
        this.loadDetail(routeDocId);
      }
      if (this.results().length === 0) {
        this.loadList(!routeDocId);
      }
    });
  }

  loadReferenceData(): void {
    this.api.listSchemas(false).subscribe({
      next: (res) => this.schemas.set(res.schemas ?? []),
      error: () => {},
    });
    this.api.listModels({ taskId: 'shipping.document.extract' }).subscribe({
      next: (res) => this.allModels.set(res.profiles ?? []),
      error: () => {},
    });
  }

  loadList(autoSelectFirst = false): void {
    this.listLoading.set(true);
    this.listError.set(null);

    this.api
      .listExtractionResults({
        targetSchema: this.selectedSchema() || undefined,
        status: this.selectedStatus() || undefined,
        modelProfileId: this.selectedModelFilter() || undefined,
        search: this.searchQuery() || undefined,
        onlyWithResults: this.onlyWithResults(),
        page: 1,
        pageSize: 100,
      })
      .subscribe({
        next: (res) => {
          this.totalCount.set(res.total ?? 0);
          this.results.set(res.items ?? []);
          this.listLoading.set(false);

          if (autoSelectFirst && res.items?.length > 0 && !this.selectedDocId()) {
            this.selectDocument(res.items[0].docId);
          }
        },
        error: (err) => {
          this.listLoading.set(false);
          const statusInfo = err?.status ? `HTTP ${err.status}` : 'Network/Blocked';
          this.listError.set(
            err?.error?.error ||
              `Unable to connect to PC Backend (${this.apiConfig.displayOrigin()}) [${statusInfo}].`
          );
        },
      });
  }

  selectDocument(docId: string): void {
    if (this.selectedDocId() === docId && this.detail()?.docId === docId) return;
    this.selectedDocId.set(docId);
    this.router.navigate(['/results', docId], { replaceUrl: true });
    this.loadDetail(docId);
  }

  loadDetail(docId: string): void {
    this.detailLoading.set(true);
    this.detailError.set(null);
    this.dryRunResult.set(null);
    this.dryRunError.set(null);
    this.highlightedBlockIds.set([]);

    this.api.getExtractionResultDetail(docId, true).subscribe({
      next: (res) => {
        this.detail.set(res);
        this.detailLoading.set(false);

        // Pick best default tab depending on available data
        if (res.hasDraft) {
          this.viewMode.set('model');
        } else if (res.hasFinal) {
          this.viewMode.set('final');
        } else if (res.hasProjectedTables) {
          this.viewMode.set('db');
        } else {
          this.viewMode.set('model');
        }

        // Pre-select a matching model profile for live dry-run
        const candidates = this.applicableModelsForDoc();
        const preferred =
          candidates.find((c) => c.profileId === res.modelProfileId) ??
          candidates.find((c) => c.profileId.includes('v3')) ??
          candidates[0];
        this.selectedDryRunProfile.set(preferred?.profileId ?? '');
      },
      error: (err) => {
        this.detailLoading.set(false);
        this.detailError.set(
          err?.error?.error || `Failed to load extraction results for ${docId}.`
        );
      },
    });
  }

  runLiveDryRun(): void {
    const docId = this.selectedDocId();
    if (!docId || this.dryRunning()) return;

    this.dryRunning.set(true);
    this.dryRunError.set(null);
    const profile = this.selectedDryRunProfile() || undefined;

    this.api.dryRunModelExtraction(docId, profile).subscribe({
      next: (res) => {
        this.dryRunning.set(false);
        this.dryRunResult.set(res);
        if (res.success) {
          this.viewMode.set('dryrun');
        } else {
          this.dryRunError.set(
            `${res.errorCode || 'DRY_RUN_FAILED'}: ${res.errorMessage || 'Model inference failed.'}`
          );
        }
      },
      error: (err) => {
        this.dryRunning.set(false);
        this.dryRunError.set(
          err?.error?.error || err?.message || 'Live dry-run request failed.'
        );
      },
    });
  }

  reconnectFromBanner(): void {
    this.apiConfig.setCustomBackendUrl(this.quickBackendUrl());
  }

  getRowsForTable(table: TableResultSection): TableRow[] {
    const mode = this.viewMode();
    if (mode === 'final') return table.finalRows;
    if (mode === 'dryrun') return table.modelRows;
    return table.modelRows;
  }

  getVisibleColumns(table: TableResultSection): TableColumnDef[] {
    const mode = this.viewMode();
    let cols = table.columns;

    if (!this.showAllDdlColumns() && mode !== 'db') {
      cols = cols.filter((c) => c.isMapped);
    }

    if (this.hideEmptyColumns()) {
      if (mode === 'db') {
        const dbRows = table.projectedDbRows;
        if (dbRows.length > 0) {
          cols = cols.filter(
            (c) =>
              c.isPrimaryKey ||
              c.isForeignKey ||
              c.isSequence ||
              dbRows.some((r) => r[c.columnName] !== null && r[c.columnName] !== undefined && String(r[c.columnName]).trim() !== '')
          );
        }
      } else {
        const rows = this.getRowsForTable(table);
        if (rows.length > 0) {
          cols = cols.filter(
            (c) =>
              c.required ||
              c.isPrimaryKey ||
              c.isForeignKey ||
              c.isSequence ||
              rows.some((r) => {
                const cell = r.cells[c.columnName];
                return (
                  cell &&
                  ((cell.value !== null && cell.value !== undefined && cell.value.trim() !== '') ||
                    cell.issues.length > 0 ||
                    cell.changedFromModel)
                );
              })
          );
        }
      }
    }

    return cols;
  }

  getCell(row: TableRow, columnName: string): TableCell | null {
    return row.cells[columnName] ?? null;
  }

  getDbValue(dbRow: Record<string, any>, columnName: string): string {
    const val = dbRow[columnName];
    if (val === null || val === undefined || val === '') return '—';
    return String(val);
  }

  getPreviewEntries(item: ExtractionResultSummary): { col: string; val: string }[] {
    return Object.entries(item.headerPreview || {})
      .filter(([, v]) => v !== null && v !== undefined && String(v).trim() !== '')
      .slice(0, 3)
      .map(([col, val]) => ({ col, val: String(val) }));
  }

  getChildCountEntries(item: ExtractionResultSummary): { key: string; count: number }[] {
    return Object.entries(item.childCounts || {}).map(([key, count]) => ({ key, count }));
  }

  toggleDdlDrawer(tableName: string): void {
    const current = this.expandedDdlTables();
    this.expandedDdlTables.set({ ...current, [tableName]: !current[tableName] });
  }

  focusCellEvidence(ev: TableCellEvidence, event?: Event): void {
    event?.stopPropagation();
    if (!this.showSourcePane()) {
      this.showSourcePane.set(true);
    }
    if (ev.blockId) {
      this.highlightedBlockIds.set([ev.blockId]);
      this.focusBlockRequest.set({ blockId: ev.blockId, nonce: ++this.focusNonce });
    }
  }

  exportCurrentCsv(): void {
    const doc = this.detail();
    const tables = this.activeTables();
    if (!doc || tables.length === 0) return;

    const lines: string[] = [];
    const esc = (v: any) => {
      const s = v === null || v === undefined ? '' : String(v);
      return /[",\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
    };

    for (const tbl of tables) {
      const cols = this.getVisibleColumns(tbl);
      lines.push(`# TABLE: ${tbl.tableName} (${tbl.role})`);
      lines.push(cols.map((c) => esc(c.columnName)).join(','));

      if (this.viewMode() === 'db') {
        for (const r of tbl.projectedDbRows) {
          lines.push(cols.map((c) => esc(r[c.columnName])).join(','));
        }
      } else {
        for (const r of this.getRowsForTable(tbl)) {
          lines.push(cols.map((c) => esc(r.cells[c.columnName]?.value)).join(','));
        }
      }
      lines.push('');
    }

    const blob = new Blob([lines.join('\n')], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `${doc.docId}_${doc.targetSchema}_${this.viewMode()}.csv`;
    a.click();
    URL.revokeObjectURL(url);
  }

  copyTableJson(): void {
    const tables = this.activeTables();
    if (tables.length === 0) return;

    const output: Record<string, any[]> = {};
    for (const tbl of tables) {
      const cols = this.getVisibleColumns(tbl);
      if (this.viewMode() === 'db') {
        output[tbl.tableName] = tbl.projectedDbRows;
      } else {
        output[tbl.tableName] = this.getRowsForTable(tbl).map((row) => {
          const obj: Record<string, any> = {};
          for (const col of cols) {
            obj[col.columnName] = row.cells[col.columnName]?.value ?? null;
          }
          return obj;
        });
      }
    }

    navigator.clipboard?.writeText(JSON.stringify(output, null, 2)).then(() => {
      this.copyToast.set('Copied table-column JSON to clipboard.');
      setTimeout(() => this.copyToast.set(null), 2500);
    });
  }
}
