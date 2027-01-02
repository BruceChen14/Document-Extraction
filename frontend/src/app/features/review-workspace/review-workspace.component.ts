import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import {
  ChildGroupDraft,
  DocumentBlock,
  DocumentSchemaSpec,
  ExtractionField,
  GenericDraftExtraction,
  HighlightOverlay,
  ReviewDetailResponse,
  SchemaChildGroupSpec,
  SchemaFieldSpec,
  SchemaSummaryItem,
  ValidationIssue,
} from '../../core/models/document.model';
import {
  ManualBboxSelection,
  PdfViewerComponent,
} from './components/pdf-viewer/pdf-viewer.component';
import {
  EmailViewerComponent,
  ManualEmailSelection,
} from './components/email-viewer/email-viewer.component';
import {
  ManualBlockSelection,
  StructuredBlockViewerComponent,
} from './components/structured-block-viewer/structured-block-viewer.component';

@Component({
  selector: 'app-review-workspace',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, PdfViewerComponent, EmailViewerComponent, StructuredBlockViewerComponent],
  templateUrl: './review-workspace.component.html',
  styleUrl: './review-workspace.component.css',
})
export class ReviewWorkspaceComponent implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly api = inject(ApiService);

  docId = signal('');
  loading = signal(true);
  saving = signal(false);
  detail = signal<ReviewDetailResponse | null>(null);
  schemaSpec = signal<DocumentSchemaSpec | null>(null);
  working = signal<GenericDraftExtraction | null>(null);
  issues = signal<ValidationIssue[]>([]);
  normalizedPreview = signal<any>(null);

  activeFieldPath = signal<string | null>(null);
  targetPdfPage = signal<number | null>(null);
  manualSelectFieldPath = signal<string | null>(null);
  errorsExpanded = signal(false);
  focusBlockRequest = signal<{ blockId: string; nonce: number } | null>(null);
  private focusNonce = 0;

  reviewer = signal('reviewer_local');
  reviewNote = signal('');
  ackWarnings = signal<Record<string, boolean>>({});
  showRejectDialog = signal(false);
  rejectReason = signal('');
  toastMessage = signal<{ type: 'success' | 'error'; text: string } | null>(null);
  availableSchemas = signal<SchemaSummaryItem[]>([]);
  reclassifySchema = signal('SI_V1');

  private blockIndex = new Map<string, { block: DocumentBlock; page: number }>();

  headerFields = computed<SchemaFieldSpec[]>(() => this.schemaSpec()?.header?.fields ?? []);
  childGroups = computed<SchemaChildGroupSpec[]>(() => this.schemaSpec()?.childGroups ?? []);

  blockingErrors = computed(() =>
    this.issues().filter((i) => i.severity === 'BLOCKING_ERROR')
  );
  visibleBlockingErrors = computed(() =>
    this.errorsExpanded() ? this.blockingErrors() : this.blockingErrors().slice(0, 3)
  );
  warnings = computed(() => this.issues().filter((i) => i.severity === 'WARNING'));
  distinctWarningCodes = computed(() => [
    ...new Set(this.warnings().map((w) => w.errorCode)),
  ]);

  isEmail = computed(() => this.detail()?.sourceType === 'EMAIL');
  isDocx = computed(() => this.detail()?.sourceType === 'DOCX');
  isReadOnly = computed(() => this.detail()?.status !== 'PENDING_REVIEW');

  pdfSourceUrl = computed(() => (this.docId() ? this.api.getSourceUrl(this.docId()) : ''));

  overlays = computed<HighlightOverlay[]>(() => {
    const w = this.working();
    if (!w) return [];
    const errorPaths = new Set(this.blockingErrors().map((e) => e.fieldPath));
    const activePath = this.activeFieldPath();
    const list: HighlightOverlay[] = [];

    const addFieldOverlays = (fieldPath: string, label: string, field: ExtractionField | undefined) => {
      if (!field?.evidence?.length) return;
      const isManual = field.origin === 'MANUAL';
      const hasError = errorPaths.has(fieldPath);
      const isActive = activePath === fieldPath;

      for (const ev of field.evidence) {
        if (ev.bbox && ev.bbox.length === 4 && ev.page) {
          list.push({
            fieldPath,
            label,
            page: ev.page,
            bbox: [ev.bbox[0], ev.bbox[1], ev.bbox[2], ev.bbox[3]],
            isActive,
            hasError,
            isManual,
            quote: ev.quote || undefined,
          });
        } else if (ev.blockId) {
          const entry = this.blockIndex.get(ev.blockId);
          if (entry?.block.bbox && entry.block.bbox.length === 4) {
            list.push({
              fieldPath,
              label,
              page: entry.page,
              bbox: [
                entry.block.bbox[0],
                entry.block.bbox[1],
                entry.block.bbox[2],
                entry.block.bbox[3],
              ],
              isActive,
              hasError,
              isManual,
              quote: ev.quote || entry.block.text,
            });
          }
        }
      }
    };

    for (const fieldSpec of this.headerFields()) {
      addFieldOverlays(fieldSpec.key, fieldSpec.label, w[fieldSpec.key]);
    }

    for (const groupSpec of this.childGroups()) {
      const groupObj = w[groupSpec.key] as ChildGroupDraft | undefined;
      (groupObj?.items ?? []).forEach((item, idx) => {
        for (const subField of groupSpec.fields) {
          const path = `${groupSpec.key}.items[${idx}].${subField.key}`;
          addFieldOverlays(path, `${groupSpec.label} #${idx + 1} ${subField.label}`, item[subField.key]);
        }
      });
    }

    return list;
  });

  highlightedEmailBlockIds = computed<string[]>(() => {
    const path = this.activeFieldPath();
    const w = this.working();
    if (!path || !w) return [];
    const field = this.getFieldByPath(w, path);
    if (!field) return [];
    return (field.evidence ?? []).map((e) => e.blockId).filter((id): id is string => !!id);
  });

  ngOnInit(): void {
    this.route.paramMap.subscribe((params) => {
      const id = params.get('docId') ?? '';
      this.docId.set(id);
      if (id) {
        this.loadDetail(id);
      }
    });
  }

  loadDetail(docId: string): void {
    this.loading.set(true);
    this.toastMessage.set(null);
    this.errorsExpanded.set(false);
    this.api.getReviewDetail(docId).subscribe({
      next: (res) => {
        this.detail.set(res);
        this.issues.set(res.validationIssues ?? []);
        this.normalizedPreview.set(res.normalizedPreview ?? null);
        this.buildBlockIndex(res);

        // Synthesize an immediate spec from workingExtraction so UI renders even before/without schema endpoint
        const fallbackSpec = this.inferFallbackSpec(res);
        this.schemaSpec.set(fallbackSpec);

        const clone = res.workingExtraction
          ? (JSON.parse(JSON.stringify(res.workingExtraction)) as GenericDraftExtraction)
          : this.createEmptyExtraction(fallbackSpec);
        this.ensureExtractionMatchesSpec(clone, fallbackSpec);
        this.working.set(clone);

        // Auto-focus the first blocking error field if present
        const firstErr = (res.validationIssues ?? []).find((i) => i.severity === 'BLOCKING_ERROR');
        if (firstErr) {
          this.selectField(firstErr.fieldPath);
        }
        this.loading.set(false);

        // Load authoritative Schema Spec from backend Registry (skip when AUTO)
        if (res.targetSchema && res.targetSchema !== 'AUTO') {
          this.api.getSchemaSpec(res.targetSchema, res.schemaVersion).subscribe({
            next: (spec) => {
              if (spec?.header?.fields) {
                this.schemaSpec.set(spec);
                const current = this.working();
                if (current) {
                  this.ensureExtractionMatchesSpec(current, spec);
                  this.working.set({ ...current });
                }
              }
            },
            error: () => {
              // Keep synthesized fallback spec cleanly
            },
          });
        }

        // Load available schemas for Reclassify selector when classification is needed
        if (res.targetSchema === 'AUTO' || (res.validationIssues ?? []).some((i) => i.errorCode === 'CLASSIFICATION_REQUIRED')) {
          this.api.listSchemas(false).subscribe({
            next: (schRes) => {
              this.availableSchemas.set(schRes.schemas ?? []);
              if (schRes.schemas?.length) {
                this.reclassifySchema.set(schRes.schemas[0].targetSchema);
              }
            },
            error: () => {},
          });
        }
      },
      error: (err) => {
        this.loading.set(false);
        this.toastMessage.set({
          type: 'error',
          text: err?.error?.error || 'Failed to load review details.',
        });
      },
    });
  }

  toggleErrorsExpanded(): void {
    this.errorsExpanded.set(!this.errorsExpanded());
  }

  selectField(fieldPath: string): void {
    this.activeFieldPath.set(fieldPath);
    const matchingOverlay = this.overlays().find((o) => o.fieldPath === fieldPath);
    if (matchingOverlay) {
      this.targetPdfPage.set(matchingOverlay.page);
    }
  }

  jumpToErrorField(fieldPath: string): void {
    this.selectField(fieldPath);
    setTimeout(() => {
      const target = document.querySelector(`[data-field-path="${CSS.escape(fieldPath)}"]`);
      target?.scrollIntoView({ behavior: 'smooth', block: 'center' });
    }, 20);
  }

  focusEvidence(fieldPath: string, ev: { blockId?: string | null; page?: number | null }, event: Event): void {
    event.stopPropagation();
    this.activeFieldPath.set(fieldPath);
    if (ev.page) {
      this.targetPdfPage.set(ev.page);
    } else if (ev.blockId) {
      const entry = this.blockIndex.get(ev.blockId);
      if (entry) {
        this.targetPdfPage.set(entry.page);
      }
    }
    if (ev.blockId) {
      this.focusBlockRequest.set({ blockId: ev.blockId, nonce: ++this.focusNonce });
    }
  }

  getFieldIssues(fieldPath: string): ValidationIssue[] {
    return this.issues().filter(
      (i) => i.fieldPath === fieldPath || i.fieldPath.startsWith(`${fieldPath}.`)
    );
  }

  getHeaderField(form: GenericDraftExtraction, key: string): ExtractionField {
    if (!form[key]) {
      form[key] = this.emptyField();
    }
    return form[key];
  }

  getChildGroupItems(form: GenericDraftExtraction, groupKey: string): Record<string, ExtractionField>[] {
    const group = form[groupKey] as ChildGroupDraft | undefined;
    return group?.items ?? [];
  }

  getChildField(item: Record<string, ExtractionField>, key: string): ExtractionField {
    if (!item[key]) {
      item[key] = this.emptyField();
    }
    return item[key];
  }

  getNormalizedScalar(fieldSpec: SchemaFieldSpec): string | null {
    const data = this.normalizedPreview()?.data;
    if (!data) return null;
    return this.formatNormalizedValue(fieldSpec, data);
  }

  getNormalizedChildValue(groupKey: string, idx: number, fieldSpec: SchemaFieldSpec): string | null {
    const items = this.normalizedPreview()?.data?.[groupKey];
    if (!Array.isArray(items) || idx >= items.length) return null;
    return this.formatNormalizedValue(fieldSpec, items[idx]);
  }

  private formatNormalizedValue(fieldSpec: SchemaFieldSpec, container: any): string | null {
    if (!container) return null;
    const dt = (fieldSpec.dataType || 'string').toLowerCase();
    const key = fieldSpec.key;

    if (dt === 'master_data:ports' && container[key]?.unlocode) {
      return `UN/LOCODE: ${container[key].unlocode}`;
    }
    if (dt === 'weight_kg' && container[`${key}Kg`] != null) {
      return `${container[`${key}Kg`]} kg`;
    }
    if (dt === 'dimension_cm' && container[`${key}Cm`] != null) {
      return `${container[`${key}Cm`]} cm`;
    }
    if (dt === 'temperature_c' && container[`${key}C`] != null) {
      return `${container[`${key}C`]} °C`;
    }
    if (dt.startsWith('master_data:') && container[key]) {
      return `Code: ${container[key]}`;
    }
    if (dt === 'date' && container[key]) {
      return `${container[key]}`;
    }
    return null;
  }

  onFieldValueChanged(field: ExtractionField, newValue: string): void {
    const trimmed = newValue.trim();
    field.rawValue = trimmed.length > 0 ? newValue : null;
    field.status = trimmed.length > 0 ? 'PRESENT' : 'NOT_FOUND';
    field.origin = 'MANUAL';
    if (field.status === 'NOT_FOUND') {
      field.evidence = [];
    }
    this.working.set({ ...this.working()! });
  }

  removeEvidence(field: ExtractionField, index: number): void {
    const w = this.working();
    if (!w) return;
    field.evidence = (field.evidence ?? []).filter((_, i) => i !== index);
    field.origin = 'MANUAL';
    this.working.set({ ...w });
  }

  toggleManualEvidence(fieldPath: string): void {
    if (this.manualSelectFieldPath() === fieldPath) {
      this.manualSelectFieldPath.set(null);
    } else {
      this.activeFieldPath.set(fieldPath);
      this.manualSelectFieldPath.set(fieldPath);
    }
  }

  onManualPdfBboxSelected(sel: ManualBboxSelection): void {
    const w = this.working();
    if (!w) return;
    const field = this.getFieldByPath(w, sel.fieldPath);
    if (!field) return;

    const pageObj = this.detail()?.representation?.pages?.find((p) => p.page_num === sel.page);
    let suggestedQuote = field.rawValue || '';
    if (pageObj) {
      const overlapping = pageObj.blocks.filter((b) => {
        if (!b.bbox || b.bbox.length !== 4) return false;
        const cx = (b.bbox[0] + b.bbox[2]) / 2;
        const cy = (b.bbox[1] + b.bbox[3]) / 2;
        return cx >= sel.bbox[0] && cx <= sel.bbox[2] && cy >= sel.bbox[1] && cy <= sel.bbox[3];
      });
      if (overlapping.length > 0) {
        suggestedQuote = overlapping.map((b) => b.text).join(' ');
      }
    }

    field.origin = 'MANUAL';
    field.evidence = [
      ...(field.evidence ?? []),
      {
        page: sel.page,
        bbox: sel.bbox,
        quote: suggestedQuote || 'Manual PDF selection',
      },
    ];
    if (!field.rawValue && suggestedQuote) {
      field.rawValue = suggestedQuote;
      field.status = 'PRESENT';
    }

    this.manualSelectFieldPath.set(null);
    this.working.set({ ...w });
    this.toastMessage.set({
      type: 'success',
      text: `Attached Manual PDF Evidence (Page ${sel.page}) to ${sel.fieldPath}.`,
    });
  }

  onManualEmailTextSelected(sel: ManualEmailSelection): void {
    const w = this.working();
    if (!w) return;
    const field = this.getFieldByPath(w, sel.fieldPath);
    if (!field) return;

    field.origin = 'MANUAL';
    const existing = field.evidence ?? [];
    const alreadyExists = existing.some(
      (e) => (e.blockId ?? null) === (sel.blockId ?? null) && e.quote === sel.quote
    );
    if (!alreadyExists) {
      field.evidence = [
        ...existing,
        {
          blockId: sel.blockId ?? null,
          quote: sel.quote,
        },
      ];
    }
    if (!field.rawValue) {
      field.rawValue = sel.quote;
      field.status = 'PRESENT';
    }

    this.manualSelectFieldPath.set(null);
    this.working.set({ ...w });
    this.toastMessage.set({
      type: 'success',
      text: alreadyExists
        ? `Evidence already attached to ${sel.fieldPath}.`
        : `Attached Manual Email Evidence to ${sel.fieldPath}.`,
    });
  }

  onManualStructuredBlockSelected(sel: ManualBlockSelection): void {
    const w = this.working();
    if (!w) return;
    const field = this.getFieldByPath(w, sel.fieldPath);
    if (!field) return;

    field.origin = 'MANUAL';
    const existing = field.evidence ?? [];
    const alreadyExists = existing.some(
      (e) => (e.blockId ?? null) === sel.blockId && e.quote === sel.quote
    );
    if (!alreadyExists) {
      field.evidence = [
        ...existing,
        {
          blockId: sel.blockId,
          quote: sel.quote,
        },
      ];
    }
    if (!field.rawValue) {
      field.rawValue = sel.quote;
      field.status = 'PRESENT';
    }

    this.manualSelectFieldPath.set(null);
    this.working.set({ ...w });
    this.toastMessage.set({
      type: 'success',
      text: alreadyExists
        ? `Block Evidence (${sel.blockId}) already attached to ${sel.fieldPath}.`
        : `Attached Block Evidence (${sel.blockId}) to ${sel.fieldPath}.`,
    });
  }

  reclassifyAndExtract(): void {
    if (!this.docId() || !this.reclassifySchema()) return;
    this.saving.set(true);
    this.toastMessage.set(null);
    this.api.reclassifyDocument(this.docId(), this.reclassifySchema(), this.reviewer(), true).subscribe({
      next: (res) => {
        this.saving.set(false);
        this.toastMessage.set({
          type: 'success',
          text: `Reclassified to ${res.targetSchema} and triggered re-extraction (status=${res.status}).`,
        });
        this.loadDetail(this.docId());
      },
      error: (err) => {
        this.saving.set(false);
        this.toastMessage.set({
          type: 'error',
          text: err?.error?.error || 'Reclassification failed.',
        });
      },
    });
  }

  addChildRow(groupSpec: SchemaChildGroupSpec): void {
    const w = this.working();
    if (!w) return;
    if (!w[groupSpec.key]) {
      w[groupSpec.key] = { status: 'NOT_FOUND', items: [], evidence: [] };
    }
    const group = w[groupSpec.key] as ChildGroupDraft;
    const newItem: Record<string, ExtractionField> = {};
    for (const subField of groupSpec.fields) {
      newItem[subField.key] = this.emptyField();
    }
    group.items = [...(group.items ?? []), newItem];
    group.status = 'PRESENT';
    this.working.set({ ...w });
  }

  removeChildRow(groupSpec: SchemaChildGroupSpec, index: number): void {
    const w = this.working();
    if (!w || !w[groupSpec.key]) return;
    const group = w[groupSpec.key] as ChildGroupDraft;
    group.items = (group.items ?? []).filter((_, i) => i !== index);
    if (group.items.length === 0) {
      group.status = 'NOT_FOUND';
    }
    this.working.set({ ...w });
  }

  // Backward-compatible helpers for existing unit tests or keyboard shortcuts
  addContainer(): void {
    const group = this.childGroups().find((g) => g.key === 'containers') ?? this.childGroups()[0];
    if (group) this.addChildRow(group);
  }

  removeContainer(index: number): void {
    const group = this.childGroups().find((g) => g.key === 'containers') ?? this.childGroups()[0];
    if (group) this.removeChildRow(group, index);
  }

  toggleWarningAck(code: string, checked: boolean): void {
    this.ackWarnings.set({ ...this.ackWarnings(), [code]: checked });
  }

  saveDraft(): void {
    const w = this.working();
    if (!w || !this.docId()) return;
    this.saving.set(true);
    this.toastMessage.set(null);

    this.api.saveReviewDraft(this.docId(), w, this.reviewer(), this.reviewNote()).subscribe({
      next: (res) => {
        this.saving.set(false);
        this.issues.set(res.issues ?? []);
        this.normalizedPreview.set(res.normalizedPreview ?? null);
        this.toastMessage.set({
          type: 'success',
          text: `Draft saved & re-validated (${res.blockingErrorCount} blocking errors, ${res.warningCount} warnings).`,
        });
      },
      error: (err) => {
        this.saving.set(false);
        this.toastMessage.set({
          type: 'error',
          text: err?.error?.error || 'Failed to save draft.',
        });
      },
    });
  }

  approve(): void {
    const w = this.working();
    if (!w || !this.docId()) return;

    const acknowledged = Object.entries(this.ackWarnings())
      .filter(([, checked]) => checked)
      .map(([code]) => code);

    this.saving.set(true);
    this.toastMessage.set(null);

    this.api.approveReview(this.docId(), w, this.reviewer(), acknowledged, this.reviewNote()).subscribe({
      next: (res) => {
        this.saving.set(false);
        this.issues.set(res.issues ?? []);
        if (res.approved) {
          this.toastMessage.set({
            type: 'success',
            text: `Document approved (HUMAN_APPROVED). ${res.auditRecordsCreated} audit record(s) saved.`,
          });
          this.loadDetail(this.docId());
        }
      },
      error: (err) => {
        this.saving.set(false);
        if (err?.status === 422 && err?.error?.issues) {
          this.issues.set(err.error.issues);
          this.toastMessage.set({
            type: 'error',
            text: `Approval rejected by backend validator: ${err.error.blockingErrorCount} blocking error(s) remaining.`,
          });
        } else {
          this.toastMessage.set({
            type: 'error',
            text: err?.error?.error || 'Failed to approve document.',
          });
        }
      },
    });
  }

  submitReject(): void {
    if (!this.rejectReason().trim() || !this.docId()) return;
    this.saving.set(true);
    this.api.rejectReview(this.docId(), this.rejectReason().trim(), this.reviewer()).subscribe({
      next: () => {
        this.saving.set(false);
        this.showRejectDialog.set(false);
        this.router.navigate(['/reviews']);
      },
      error: (err) => {
        this.saving.set(false);
        this.toastMessage.set({
          type: 'error',
          text: err?.error?.error || 'Failed to reject document.',
        });
      },
    });
  }

  private buildBlockIndex(detail: ReviewDetailResponse): void {
    this.blockIndex.clear();
    const repr = detail.representation;
    if (!repr) return;
    for (const page of repr.pages ?? []) {
      for (const blk of page.blocks ?? []) {
        this.blockIndex.set(blk.block_id, { block: blk, page: page.page_num });
      }
    }
    for (const blk of repr.email?.blocks ?? []) {
      this.blockIndex.set(blk.block_id, { block: blk, page: 1 });
    }
  }

  private getFieldByPath(w: GenericDraftExtraction, path: string): ExtractionField | null {
    const childMatch = /^([^.\[]+)\.items\[(\d+)\]\.([^.\[]+)$/.exec(path);
    if (childMatch) {
      const groupKey = childMatch[1];
      const idx = Number(childMatch[2]);
      const prop = childMatch[3];
      const group = w[groupKey] as ChildGroupDraft | undefined;
      return group?.items?.[idx]?.[prop] ?? null;
    }

    const val = w[path];
    return val && typeof val === 'object' && 'status' in val ? (val as ExtractionField) : null;
  }

  private emptyField(): ExtractionField {
    return {
      rawValue: null,
      status: 'NOT_FOUND',
      origin: 'MANUAL',
      evidence: [],
    };
  }

  private createEmptyExtraction(spec: DocumentSchemaSpec): GenericDraftExtraction {
    const result: GenericDraftExtraction = {
      schema: spec.targetSchema,
      schemaVersion: spec.schemaVersion,
    };
    this.ensureExtractionMatchesSpec(result, spec);
    return result;
  }

  private ensureExtractionMatchesSpec(extraction: GenericDraftExtraction, spec: DocumentSchemaSpec): void {
    for (const field of spec.header.fields) {
      if (!extraction[field.key]) {
        extraction[field.key] = this.emptyField();
      }
    }
    for (const group of spec.childGroups) {
      if (!extraction[group.key]) {
        extraction[group.key] = { status: 'NOT_FOUND', items: [], evidence: [] };
      }
      const g = extraction[group.key] as ChildGroupDraft;
      if (!Array.isArray(g.items)) {
        g.items = [];
      }
      for (const item of g.items) {
        for (const sub of group.fields) {
          if (!item[sub.key]) {
            item[sub.key] = this.emptyField();
          }
        }
      }
    }
  }

  private inferFallbackSpec(res: ReviewDetailResponse): DocumentSchemaSpec {
    const headerFields: SchemaFieldSpec[] = [];
    const childGroups: SchemaChildGroupSpec[] = [];
    const src = res.workingExtraction;

    if (src && typeof src === 'object') {
      for (const [key, value] of Object.entries(src)) {
        if (key === 'schema' || key === 'schemaVersion') continue;
        if (value && typeof value === 'object' && Array.isArray((value as any).items)) {
          const items = (value as any).items as Record<string, any>[];
          const subKeys = items.length > 0 ? Object.keys(items[0]) : [];
          childGroups.push({
            key,
            label: this.humanizeKey(key),
            required: false,
            fields: subKeys.map((sk) => ({
              key: sk,
              label: this.humanizeKey(sk),
              dataType: 'string',
              required: false,
            })),
          });
        } else if (value && typeof value === 'object') {
          headerFields.push({
            key,
            label: this.humanizeKey(key),
            dataType: 'string',
            required: false,
          });
        }
      }
    }

    return {
      targetSchema: res.targetSchema,
      schemaVersion: res.schemaVersion,
      displayName: res.targetSchema,
      maturity: 'DRAFT',
      enabled: true,
      header: { fields: headerFields },
      childGroups,
    };
  }

  private humanizeKey(key: string): string {
    return key
      .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
      .replace(/_/g, ' ')
      .replace(/^./, (c) => c.toUpperCase());
  }
}
