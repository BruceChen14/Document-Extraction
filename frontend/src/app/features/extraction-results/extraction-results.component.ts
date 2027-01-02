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
  ModelRunTableResult,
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

export type ResultViewMode = 'compare' | 'model' | 'final' | 'db' | 'dryrun';

export interface CompareRowItem {
  rowIndex: number;
  columnName: string;
  label: string;
  sqlType: string;
  required: boolean;
  requiresInternalMapping: boolean;
  internalMappingNote?: string | null;
  gtValue: string | null;
  hasAnyDiff: boolean;
  cellsByProfile: Record<
    string,
    {
      value: string | null;
      status: 'match' | 'miss' | 'extra' | 'empty';
      deltaVsBaseline?: 'improved' | 'regressed' | null;
      evidence: TableCellEvidence[];
    }
  >;
  hasBaselineDelta: boolean;
}

export interface ProfileCompareScore {
  allMatched: number;
  allTotal: number;
  allRate: number | null;
  directMatched: number;
  directTotal: number;
  directRate: number | null;
  mappedMatched: number;
  mappedTotal: number;
}

export interface CompareTableSection {
  tableName: string;
  role: 'HEADER' | 'CHILD';
  displayLabel: string;
  maxRowCount: number;
  rows: CompareRowItem[];
}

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
  availableTemplates = signal<string[]>([]);
  availableModelProfiles = signal<string[]>([]);
  availableSourceTags = signal<string[]>([]);

  selectedSchema = signal('');
  selectedStatus = signal('');
  selectedTemplate = signal('');
  selectedIngestionSource = signal('');
  selectedGoodsMode = signal('');
  selectedSourceTag = signal('');
  selectedModelFilter = signal('');
  selectedRequiredModels = signal<string[]>([]);
  searchQuery = signal('');
  onlyWithResults = signal(true);
  onlyMultiModel = signal(false);

  hasActiveFilters = computed(
    () =>
      !!this.selectedSchema() ||
      !!this.selectedStatus() ||
      !!this.selectedTemplate() ||
      !!this.selectedIngestionSource() ||
      !!this.selectedGoodsMode() ||
      !!this.selectedSourceTag() ||
      !!this.selectedModelFilter() ||
      this.selectedRequiredModels().length > 0 ||
      !!this.searchQuery().trim() ||
      this.onlyMultiModel()
  );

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
  onlyCompareDiffs = signal(false);
  onlyBaselineDelta = signal(false);
  selectedCompareProfiles = signal<string[]>([]);
  baselineCompareProfile = signal<string>('');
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

  savedModelRuns = computed<ModelRunTableResult[]>(() => {
    const runs = [...(this.detail()?.modelRuns ?? [])];
    return runs.sort((a, b) => this.modelSortRank(b.modelProfileId) - this.modelSortRank(a.modelProfileId));
  });

  visibleCompareRuns = computed<ModelRunTableResult[]>(() => {
    const runs = this.savedModelRuns();
    const picked = new Set(this.selectedCompareProfiles());
    if (picked.size === 0) return runs;
    const filtered = runs.filter((r) => picked.has(r.modelProfileId));
    return filtered.length > 0 ? filtered : runs;
  });

  compareSections = computed<CompareTableSection[]>(() => {
    const doc = this.detail();
    const runs = this.visibleCompareRuns();
    if (!doc || runs.length === 0) return [];

    const onlyDiffs = this.onlyCompareDiffs();
    const onlyDelta = this.onlyBaselineDelta();
    const hideEmpty = this.hideEmptyColumns();
    const baselineId = this.baselineCompareProfile();
    const hasBaseline = !!baselineId && runs.some((r) => r.modelProfileId === baselineId);
    const sections: CompareTableSection[] = [];

    for (const baseTable of doc.tables) {
      const gtRows = baseTable.finalRows.length > 0 ? baseTable.finalRows : baseTable.modelRows;
      const runTablesByProfile = new Map<string, TableResultSection>();
      let maxRows = gtRows.length;

      for (const run of runs) {
        const matched = run.tables.find((t) => t.tableName === baseTable.tableName);
        if (matched) {
          runTablesByProfile.set(run.modelProfileId, matched);
          if (matched.modelRows.length > maxRows) {
            maxRows = matched.modelRows.length;
          }
        }
      }

      if (baseTable.role === 'HEADER' && maxRows === 0) {
        maxRows = 1;
      }

      const mappedCols = baseTable.columns.filter((c) => c.isMapped && !!c.fieldKey);
      const rows: CompareRowItem[] = [];

      for (let rIdx = 0; rIdx < maxRows; rIdx++) {
        const gtRow = gtRows[rIdx];
        for (const col of mappedCols) {
          const gtVal = gtRow?.cells[col.columnName]?.value ?? null;
          const gtNorm = this.normCompareVal(gtVal);

          const cellsByProfile: CompareRowItem['cellsByProfile'] = {};
          let anyNonEmpty = gtNorm !== '';
          let anyDiff = false;

          for (const run of runs) {
            const rTable = runTablesByProfile.get(run.modelProfileId);
            const rCell = rTable?.modelRows[rIdx]?.cells[col.columnName];
            const mVal = rCell?.value ?? null;
            const mNorm = this.normCompareVal(mVal);
            if (mNorm !== '') anyNonEmpty = true;

            let status: 'match' | 'miss' | 'extra' | 'empty';
            if (gtNorm === '' && mNorm === '') {
              status = 'empty';
            } else if (gtNorm !== '' && mNorm === gtNorm) {
              status = 'match';
            } else if (gtNorm === '' && mNorm !== '') {
              status = 'extra';
              anyDiff = true;
            } else {
              status = 'miss';
              anyDiff = true;
            }

            cellsByProfile[run.modelProfileId] = {
              value: mVal,
              status,
              deltaVsBaseline: null,
              evidence: rCell?.evidence ?? [],
            };
          }

          let hasBaselineDelta = false;
          if (hasBaseline) {
            const baseStatus = cellsByProfile[baselineId]?.status;
            const baseOk = baseStatus === 'match' || baseStatus === 'empty';
            for (const run of runs) {
              if (run.modelProfileId === baselineId) continue;
              const cur = cellsByProfile[run.modelProfileId];
              if (!cur) continue;
              const curOk = cur.status === 'match' || cur.status === 'empty';
              if (!baseOk && curOk) {
                cur.deltaVsBaseline = 'improved';
                hasBaselineDelta = true;
              } else if (baseOk && !curOk) {
                cur.deltaVsBaseline = 'regressed';
                hasBaselineDelta = true;
              }
            }
          }

          if (hideEmpty && !anyNonEmpty) continue;
          if (onlyDiffs && !anyDiff) continue;
          if (onlyDelta && !hasBaselineDelta) continue;

          rows.push({
            rowIndex: rIdx + 1,
            columnName: col.columnName,
            label: col.label,
            sqlType: col.sqlType,
            required: col.required,
            requiresInternalMapping: !!col.requiresInternalMapping,
            internalMappingNote: col.internalMappingNote ?? null,
            gtValue: gtVal,
            hasAnyDiff: anyDiff,
            hasBaselineDelta,
            cellsByProfile,
          });
        }
      }

      if (rows.length > 0 || !hideEmpty) {
        sections.push({
          tableName: baseTable.tableName,
          role: baseTable.role,
          displayLabel: baseTable.displayLabel,
          maxRowCount: maxRows,
          rows,
        });
      }
    }

    return sections;
  });

  compareScoresByProfile = computed<Record<string, ProfileCompareScore>>(() => {
    const doc = this.detail();
    const runs = this.savedModelRuns();
    const out: Record<string, ProfileCompareScore> = {};
    if (!doc || runs.length === 0) return out;

    for (const run of runs) {
      out[run.modelProfileId] = {
        allMatched: 0,
        allTotal: 0,
        allRate: null,
        directMatched: 0,
        directTotal: 0,
        directRate: null,
        mappedMatched: 0,
        mappedTotal: 0,
      };
    }

    for (const baseTable of doc.tables) {
      const gtRows = baseTable.finalRows.length > 0 ? baseTable.finalRows : baseTable.modelRows;
      const runTablesByProfile = new Map<string, TableResultSection>();
      let maxRows = gtRows.length;

      for (const run of runs) {
        const matched = run.tables.find((t) => t.tableName === baseTable.tableName);
        if (matched) {
          runTablesByProfile.set(run.modelProfileId, matched);
          if (matched.modelRows.length > maxRows) {
            maxRows = matched.modelRows.length;
          }
        }
      }
      if (baseTable.role === 'HEADER' && maxRows === 0) maxRows = 1;

      const mappedCols = baseTable.columns.filter((c) => c.isMapped && !!c.fieldKey);
      for (let rIdx = 0; rIdx < maxRows; rIdx++) {
        const gtRow = gtRows[rIdx];
        for (const col of mappedCols) {
          const gtNorm = this.normCompareVal(gtRow?.cells[col.columnName]?.value ?? null);
          const isInternal = !!col.requiresInternalMapping;

          for (const run of runs) {
            const rTable = runTablesByProfile.get(run.modelProfileId);
            const mNorm = this.normCompareVal(rTable?.modelRows[rIdx]?.cells[col.columnName]?.value ?? null);
            if (gtNorm === '' && mNorm === '') continue;

            const sc = out[run.modelProfileId];
            const isMatch = gtNorm !== '' && mNorm === gtNorm;
            sc.allTotal++;
            if (isMatch) sc.allMatched++;

            if (isInternal) {
              sc.mappedTotal++;
              if (isMatch) sc.mappedMatched++;
            } else {
              sc.directTotal++;
              if (isMatch) sc.directMatched++;
            }
          }
        }
      }
    }

    for (const sc of Object.values(out)) {
      sc.allRate = sc.allTotal > 0 ? sc.allMatched / sc.allTotal : null;
      sc.directRate = sc.directTotal > 0 ? sc.directMatched / sc.directTotal : null;
    }
    return out;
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
        templateGroup: this.selectedTemplate() || undefined,
        ingestionSource: this.selectedIngestionSource() || undefined,
        requiredModels: this.selectedRequiredModels().length > 0 ? this.selectedRequiredModels() : undefined,
        goodsMode: this.selectedGoodsMode() || undefined,
        sourceTag: this.selectedSourceTag() || undefined,
        search: this.searchQuery() || undefined,
        onlyWithResults: this.onlyWithResults(),
        onlyMultiModel: this.onlyMultiModel(),
        page: 1,
        pageSize: 150,
      })
      .subscribe({
        next: (res) => {
          this.totalCount.set(res.total ?? 0);
          this.results.set(res.items ?? []);
          if (res.availableTemplateGroups) {
            this.availableTemplates.set(res.availableTemplateGroups);
          }
          if (res.availableModelProfiles) {
            const sortedProfiles = [...res.availableModelProfiles].sort(
              (a, b) => this.modelSortRank(b) - this.modelSortRank(a)
            );
            this.availableModelProfiles.set(sortedProfiles);
          }
          if (res.availableSourceTags) {
            this.availableSourceTags.set(res.availableSourceTags);
          }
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
        if ((res.modelRuns?.length ?? 0) > 0) {
          this.viewMode.set('compare');
        } else if (res.hasDraft) {
          this.viewMode.set('model');
        } else if (res.hasFinal) {
          this.viewMode.set('final');
        } else if (res.hasProjectedTables) {
          this.viewMode.set('db');
        } else {
          this.viewMode.set('model');
        }

        // Auto-select smart default compare columns (latest 2-3 versions when > 3 runs exist)
        this.initCompareSelection(this.savedModelRuns());

        // Pre-select a matching model profile for live dry-run
        const candidates = this.applicableModelsForDoc();
        const preferred =
          candidates.find((c) => c.profileId === res.modelProfileId) ??
          candidates.find((c) => c.profileId.includes('v6')) ??
          candidates.find((c) => c.profileId.includes('v5')) ??
          candidates.find((c) => c.profileId.includes('v4')) ??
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
          // Reload detail so persisted run also appears inside Model Compare tab
          this.api.getExtractionResultDetail(docId, true).subscribe({
            next: (updated) => {
              this.detail.set(updated);
              this.viewMode.set('compare');
            },
            error: () => this.viewMode.set('dryrun'),
          });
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

  toggleMultiModelFilter(): void {
    this.onlyMultiModel.set(!this.onlyMultiModel());
    this.selectedDocId.set(null);
    this.loadList(true);
  }

  toggleRequiredModelFilter(profileId: string): void {
    const cur = this.selectedRequiredModels();
    if (cur.includes(profileId)) {
      this.selectedRequiredModels.set(cur.filter((x) => x !== profileId));
    } else {
      this.selectedRequiredModels.set([...cur, profileId]);
    }
    this.selectedDocId.set(null);
    this.loadList(true);
  }

  clearAllFilters(): void {
    this.selectedSchema.set('');
    this.selectedStatus.set('');
    this.selectedTemplate.set('');
    this.selectedIngestionSource.set('');
    this.selectedGoodsMode.set('');
    this.selectedSourceTag.set('');
    this.selectedModelFilter.set('');
    this.selectedRequiredModels.set([]);
    this.searchQuery.set('');
    this.onlyMultiModel.set(false);
    this.selectedDocId.set(null);
    this.loadList(true);
  }

  initCompareSelection(runs: ModelRunTableResult[]): void {
    if (runs.length === 0) {
      this.selectedCompareProfiles.set([]);
      this.baselineCompareProfile.set('');
      this.onlyBaselineDelta.set(false);
      return;
    }

    // If user already picked specific profiles that exist on this doc, preserve them
    const available = new Set(runs.map((r) => r.modelProfileId));
    const kept = this.selectedCompareProfiles().filter((id) => available.has(id));
    if (kept.length >= 1) {
      this.selectedCompareProfiles.set(kept);
      if (!kept.includes(this.baselineCompareProfile())) {
        this.baselineCompareProfile.set(kept.length >= 2 ? kept[1] : '');
      }
      return;
    }

    // Otherwise auto-pick the newest 2-3 versions to avoid wide horizontal clutter
    const defaultCount = runs.length > 3 ? 2 : runs.length;
    const picked = runs.slice(0, defaultCount).map((r) => r.modelProfileId);
    this.selectedCompareProfiles.set(picked);
    this.baselineCompareProfile.set(picked.length >= 2 ? picked[1] : '');
    this.onlyBaselineDelta.set(false);
  }

  toggleCompareProfile(profileId: string): void {
    const cur = this.selectedCompareProfiles();
    if (cur.includes(profileId)) {
      if (cur.length <= 1) return; // keep at least 1 model visible
      const next = cur.filter((x) => x !== profileId);
      this.selectedCompareProfiles.set(next);
      if (this.baselineCompareProfile() === profileId) {
        this.baselineCompareProfile.set(next.length >= 2 ? next[1] : '');
      }
    } else {
      const next = [...cur, profileId].sort(
        (a, b) => this.modelSortRank(b) - this.modelSortRank(a)
      );
      this.selectedCompareProfiles.set(next);
      if (!this.baselineCompareProfile() && next.length >= 2) {
        this.baselineCompareProfile.set(next[1]);
      }
    }
  }

  selectLatestCompareProfiles(count: number): void {
    const runs = this.savedModelRuns();
    const picked = (count <= 0 ? runs : runs.slice(0, count)).map((r) => r.modelProfileId);
    this.selectedCompareProfiles.set(picked);
    this.baselineCompareProfile.set(picked.length >= 2 ? picked[1] : '');
  }

  setBaselineProfile(profileId: string): void {
    this.baselineCompareProfile.set(profileId);
    if (!profileId) {
      this.onlyBaselineDelta.set(false);
    }
  }

  modelSortRank(profileId: string): number {
    const p = (profileId || '').toLowerCase();
    if (p.includes('phi4mini-v6-q8')) return 65;
    if (p.includes('phi4mini-v6')) return 60;
    if (p.includes('phi4mini-v5-q8')) return 55;
    if (p.includes('phi4mini-v5')) return 50;
    if (p.includes('phi4mini-v4-q8')) return 45;
    if (p.includes('phi4mini-v4')) return 40;
    if (p.includes('phi4mini-v3-q8')) return 35;
    if (p.includes('phi4mini-v3')) return 30;
    if (p.includes('qwen3b-v3')) return 25;
    if (p.includes('qwen3b-v2')) return 20;
    if (p.includes('phi4mini-v2')) return 15;
    if (p.includes('llama31')) return 10;
    return 5;
  }

  shortModelLabel(profileId: string): string {
    if (profileId.includes('phi4mini-v6-q8')) return 'Phi-4 v6 (Q8)';
    if (profileId.includes('phi4mini-v5-q8')) return 'Phi-4 v5 (Q8)';
    if (profileId.includes('phi4mini-v4-q8')) return 'Phi-4 v4 (Q8)';
    if (profileId.includes('phi4mini-v3-q8')) return 'Phi-4 v3 (Q8)';
    if (profileId.includes('phi4mini-v3')) return 'Phi-4 v3 (HF)';
    if (profileId.includes('qwen3b-v3')) return 'Qwen3B v3';
    if (profileId.includes('qwen3b-v2')) return 'Qwen3B v2';
    if (profileId.includes('phi4mini-v2')) return 'Phi-4 v2';
    if (profileId.includes('llama31')) return 'llama3.1 (1-shot)';
    return profileId;
  }

  shortTemplateLabel(tpl: string | null | undefined): string {
    if (!tpl) return '';
    switch (tpl) {
      case 'CARGOSMART_OOCL_COSCO':
        return 'OOCL/COSCO';
      case 'KMTC_TEMPLATE':
        return 'KMTC';
      case 'IAL_TEMPLATE':
        return 'IAL';
      case 'ZIM_TEMPLATE':
        return '🔒 ZIM (未見)';
      case 'SITC_TEMPLATE_A':
        return 'SITC';
      case 'TSL_TEMPLATE_A':
        return 'TSL_A';
      case 'TSL_TEMPLATE_B':
        return 'TSL_B';
      default:
        return tpl;
    }
  }

  sortedRunPills(item: ExtractionResultSummary) {
    return [...(item.modelRuns ?? [])].sort(
      (a, b) => this.modelSortRank(b.modelProfileId) - this.modelSortRank(a.modelProfileId)
    );
  }

  isBestRun(item: ExtractionResultSummary, mr: { success: boolean; leafNormF1?: number | null }): boolean {
    if (!mr.success || mr.leafNormF1 == null) return false;
    const runs = (item.modelRuns ?? []).filter((r) => r.success && r.leafNormF1 != null);
    if (runs.length < 2) return false;
    const maxF1 = Math.max(...runs.map((r) => r.leafNormF1!));
    return mr.leafNormF1 >= maxF1 - 1e-6;
  }

  formatF1(f1: number | null | undefined): string {
    if (f1 === null || f1 === undefined) return '—';
    return `${(f1 * 100).toFixed(1)}%`;
  }

  private normCompareVal(val: string | null | undefined): string {
    if (!val) return '';
    return val.trim().replace(/\s+/g, ' ').toUpperCase();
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
