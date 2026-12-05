import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import {
  ContainerDraftItem,
  DocumentBlock,
  ExtractionField,
  HighlightOverlay,
  ReviewDetailResponse,
  SiV1DraftExtraction,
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

interface ScalarFieldSpec {
  key: keyof Pick<
    SiV1DraftExtraction,
    | 'bookingNo'
    | 'shipper'
    | 'consignee'
    | 'notifyParty'
    | 'portOfLoading'
    | 'portOfDischarge'
    | 'totalGrossWeight'
  >;
  label: string;
  required: boolean;
}

@Component({
  selector: 'app-review-workspace',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, PdfViewerComponent, EmailViewerComponent],
  templateUrl: './review-workspace.component.html',
  styleUrl: './review-workspace.component.css',
})
export class ReviewWorkspaceComponent implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly api = inject(ApiService);

  readonly scalarSpecs: ScalarFieldSpec[] = [
    { key: 'bookingNo', label: 'Booking No.', required: true },
    { key: 'shipper', label: 'Shipper', required: true },
    { key: 'consignee', label: 'Consignee', required: true },
    { key: 'notifyParty', label: 'Notify Party', required: false },
    { key: 'portOfLoading', label: 'Port of Loading (POL)', required: true },
    { key: 'portOfDischarge', label: 'Port of Discharge (POD)', required: true },
    { key: 'totalGrossWeight', label: 'Total Gross Weight', required: false },
  ];

  docId = signal('');
  loading = signal(true);
  saving = signal(false);
  detail = signal<ReviewDetailResponse | null>(null);
  working = signal<SiV1DraftExtraction | null>(null);
  issues = signal<ValidationIssue[]>([]);
  normalizedPreview = signal<any>(null);

  activeFieldPath = signal<string | null>(null);
  targetPdfPage = signal<number | null>(null);
  manualSelectFieldPath = signal<string | null>(null);

  reviewer = signal('reviewer_local');
  reviewNote = signal('');
  ackWarnings = signal<Record<string, boolean>>({});
  showRejectDialog = signal(false);
  rejectReason = signal('');
  toastMessage = signal<{ type: 'success' | 'error'; text: string } | null>(null);

  private blockIndex = new Map<string, { block: DocumentBlock; page: number }>();

  blockingErrors = computed(() =>
    this.issues().filter((i) => i.severity === 'BLOCKING_ERROR')
  );
  warnings = computed(() => this.issues().filter((i) => i.severity === 'WARNING'));
  distinctWarningCodes = computed(() => [
    ...new Set(this.warnings().map((w) => w.errorCode)),
  ]);

  isEmail = computed(() => this.detail()?.sourceType === 'EMAIL');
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

    for (const spec of this.scalarSpecs) {
      addFieldOverlays(spec.key, spec.label, w[spec.key]);
    }

    (w.containers?.items ?? []).forEach((item, idx) => {
      addFieldOverlays(`containers.items[${idx}].containerNo`, `Container #${idx + 1} No.`, item.containerNo);
      addFieldOverlays(`containers.items[${idx}].isoType`, `Container #${idx + 1} Type`, item.isoType);
      addFieldOverlays(`containers.items[${idx}].grossWeight`, `Container #${idx + 1} Weight`, item.grossWeight);
    });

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
    this.api.getReviewDetail(docId).subscribe({
      next: (res) => {
        this.detail.set(res);
        this.issues.set(res.validationIssues ?? []);
        this.normalizedPreview.set(res.normalizedPreview ?? null);
        this.buildBlockIndex(res);

        const clone = res.workingExtraction
          ? (JSON.parse(JSON.stringify(res.workingExtraction)) as SiV1DraftExtraction)
          : this.createEmptyExtraction(res.targetSchema, res.schemaVersion);
        this.working.set(clone);

        // Auto-focus the first blocking error field if present
        const firstErr = (res.validationIssues ?? []).find((i) => i.severity === 'BLOCKING_ERROR');
        if (firstErr) {
          this.selectField(firstErr.fieldPath);
        }
        this.loading.set(false);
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

  selectField(fieldPath: string): void {
    this.activeFieldPath.set(fieldPath);
    const matchingOverlay = this.overlays().find((o) => o.fieldPath === fieldPath);
    if (matchingOverlay) {
      this.targetPdfPage.set(matchingOverlay.page);
    }
  }

  getFieldIssues(fieldPath: string): ValidationIssue[] {
    return this.issues().filter(
      (i) => i.fieldPath === fieldPath || i.fieldPath.startsWith(`${fieldPath}.`)
    );
  }

  getNormalizedScalar(key: string): string | null {
    const data = this.normalizedPreview()?.data;
    if (!data) return null;
    if (key === 'portOfLoading' && data.portOfLoading?.unlocode) {
      return `UN/LOCODE: ${data.portOfLoading.unlocode}`;
    }
    if (key === 'portOfDischarge' && data.portOfDischarge?.unlocode) {
      return `UN/LOCODE: ${data.portOfDischarge.unlocode}`;
    }
    if (key === 'totalGrossWeight' && data.totalGrossWeightKg != null) {
      return `${data.totalGrossWeightKg} kg`;
    }
    return null;
  }

  getNormalizedContainer(idx: number): { isoType?: string; grossWeightKg?: number } | null {
    const items = this.normalizedPreview()?.data?.containers;
    if (!Array.isArray(items) || idx >= items.length) return null;
    return items[idx];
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

    // Try finding overlapping OCR/PDF block text on that page as suggested quote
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
    field.evidence = [
      ...(field.evidence ?? []),
      {
        blockId: sel.blockId ?? null,
        quote: sel.quote,
      },
    ];
    if (!field.rawValue) {
      field.rawValue = sel.quote;
      field.status = 'PRESENT';
    }

    this.manualSelectFieldPath.set(null);
    this.working.set({ ...w });
    this.toastMessage.set({
      type: 'success',
      text: `Attached Manual Email Evidence to ${sel.fieldPath}.`,
    });
  }

  addContainer(): void {
    const w = this.working();
    if (!w) return;
    const newItem: ContainerDraftItem = {
      containerNo: { rawValue: null, status: 'NOT_FOUND', origin: 'MANUAL', evidence: [] },
      isoType: { rawValue: null, status: 'NOT_FOUND', origin: 'MANUAL', evidence: [] },
      grossWeight: { rawValue: null, status: 'NOT_FOUND', origin: 'MANUAL', evidence: [] },
    };
    w.containers.items = [...w.containers.items, newItem];
    w.containers.status = 'PRESENT';
    this.working.set({ ...w });
  }

  removeContainer(index: number): void {
    const w = this.working();
    if (!w) return;
    w.containers.items = w.containers.items.filter((_, i) => i !== index);
    if (w.containers.items.length === 0) {
      w.containers.status = 'NOT_FOUND';
    }
    this.working.set({ ...w });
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

  private getFieldByPath(w: SiV1DraftExtraction, path: string): ExtractionField | null {
    const containerMatch = /^containers\.items\[(\d+)\]\.(containerNo|isoType|grossWeight)$/.exec(
      path
    );
    if (containerMatch) {
      const idx = Number(containerMatch[1]);
      const prop = containerMatch[2] as keyof ContainerDraftItem;
      return w.containers?.items?.[idx]?.[prop] ?? null;
    }
    const spec = this.scalarSpecs.find((s) => s.key === path);
    return spec ? w[spec.key] : null;
  }

  private createEmptyExtraction(schema: string, schemaVersion: string): SiV1DraftExtraction {
    const empty = (): ExtractionField => ({
      rawValue: null,
      status: 'NOT_FOUND',
      origin: 'MANUAL',
      evidence: [],
    });
    return {
      schema,
      schemaVersion,
      bookingNo: empty(),
      shipper: empty(),
      consignee: empty(),
      notifyParty: empty(),
      portOfLoading: empty(),
      portOfDischarge: empty(),
      totalGrossWeight: empty(),
      containers: { status: 'NOT_FOUND', items: [], evidence: [] },
    };
  }
}
