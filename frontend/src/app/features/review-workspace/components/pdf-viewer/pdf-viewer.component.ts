import {
  Component,
  ElementRef,
  EventEmitter,
  Input,
  OnChanges,
  OnDestroy,
  Output,
  SimpleChanges,
  ViewChild,
  signal,
} from '@angular/core';
import { CommonModule } from '@angular/common';
import * as pdfjsLib from 'pdfjs-dist';
import { HighlightOverlay } from '../../../../core/models/document.model';

pdfjsLib.GlobalWorkerOptions.workerSrc = '/assets/pdf.worker.min.mjs';

export interface ManualBboxSelection {
  fieldPath: string;
  page: number;
  bbox: [number, number, number, number];
}

@Component({
  selector: 'app-pdf-viewer',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './pdf-viewer.component.html',
  styleUrl: './pdf-viewer.component.css',
})
export class PdfViewerComponent implements OnChanges, OnDestroy {
  @Input({ required: true }) pdfUrl = '';
  @Input() overlays: HighlightOverlay[] = [];
  @Input() activeFieldPath: string | null = null;
  @Input() targetPage: number | null = null;
  @Input() manualSelectFieldPath: string | null = null;

  @Output() manualBboxSelected = new EventEmitter<ManualBboxSelection>();
  @Output() overlayClicked = new EventEmitter<string>();

  @ViewChild('pdfCanvas', { static: false }) canvasRef?: ElementRef<HTMLCanvasElement>;
  @ViewChild('scrollContainer', { static: false }) scrollRef?: ElementRef<HTMLDivElement>;
  @ViewChild('overlayLayer', { static: false }) overlayLayerRef?: ElementRef<HTMLDivElement>;

  currentPage = signal(1);
  totalPages = signal(0);
  zoom = signal(1.1);
  loading = signal(false);
  loadError = signal<string | null>(null);
  canvasWidth = signal(600);
  canvasHeight = signal(840);

  // Drag-selection state for Manual Evidence
  isDragging = signal(false);
  dragStart = { x: 0, y: 0 };
  dragRect = signal<{ left: number; top: number; width: number; height: number } | null>(null);

  private pdfDoc: pdfjsLib.PDFDocumentProxy | null = null;
  private renderTask: pdfjsLib.RenderTask | null = null;
  private loadedUrl = '';

  async ngOnChanges(changes: SimpleChanges): Promise<void> {
    if (changes['pdfUrl'] && this.pdfUrl && this.pdfUrl !== this.loadedUrl) {
      await this.loadPdf(this.pdfUrl);
    }

    if (changes['targetPage'] && this.targetPage && this.totalPages() > 0) {
      const clamped = Math.max(1, Math.min(this.targetPage, this.totalPages()));
      if (clamped !== this.currentPage()) {
        this.currentPage.set(clamped);
        await this.renderCurrentPage();
      }
      this.scrollToActiveOverlay();
    } else if (changes['activeFieldPath'] && this.activeFieldPath) {
      const active = this.overlays.find((o) => o.fieldPath === this.activeFieldPath);
      if (active && active.page !== this.currentPage() && this.totalPages() > 0) {
        this.currentPage.set(active.page);
        await this.renderCurrentPage();
      }
      this.scrollToActiveOverlay();
    }
  }

  ngOnDestroy(): void {
    this.cancelRender();
    (this.pdfDoc as any)?.destroy?.();
    this.pdfDoc = null;
  }

  get currentPageOverlays(): HighlightOverlay[] {
    return this.overlays.filter((o) => o.page === this.currentPage());
  }

  minPercent(span: number): number {
    return Math.max(1.2, span * 100);
  }

  async prevPage(): Promise<void> {
    if (this.currentPage() > 1) {
      this.currentPage.set(this.currentPage() - 1);
      await this.renderCurrentPage();
    }
  }

  async nextPage(): Promise<void> {
    if (this.currentPage() < this.totalPages()) {
      this.currentPage.set(this.currentPage() + 1);
      await this.renderCurrentPage();
    }
  }

  async setZoom(newZoom: number): Promise<void> {
    const clamped = Math.max(0.6, Math.min(2.2, Math.round(newZoom * 100) / 100));
    this.zoom.set(clamped);
    await this.renderCurrentPage();
  }

  onPointerDown(event: MouseEvent): void {
    if (!this.manualSelectFieldPath || !this.overlayLayerRef) return;
    const rect = this.overlayLayerRef.nativeElement.getBoundingClientRect();
    const x = Math.max(0, Math.min(event.clientX - rect.left, rect.width));
    const y = Math.max(0, Math.min(event.clientY - rect.top, rect.height));
    this.dragStart = { x, y };
    this.isDragging.set(true);
    this.dragRect.set({ left: x, top: y, width: 0, height: 0 });
  }

  onPointerMove(event: MouseEvent): void {
    if (!this.isDragging() || !this.overlayLayerRef) return;
    const rect = this.overlayLayerRef.nativeElement.getBoundingClientRect();
    const x = Math.max(0, Math.min(event.clientX - rect.left, rect.width));
    const y = Math.max(0, Math.min(event.clientY - rect.top, rect.height));
    this.dragRect.set({
      left: Math.min(this.dragStart.x, x),
      top: Math.min(this.dragStart.y, y),
      width: Math.abs(x - this.dragStart.x),
      height: Math.abs(y - this.dragStart.y),
    });
  }

  onPointerUp(): void {
    if (!this.isDragging() || !this.overlayLayerRef || !this.manualSelectFieldPath) {
      this.isDragging.set(false);
      this.dragRect.set(null);
      return;
    }

    const r = this.dragRect();
    const layer = this.overlayLayerRef.nativeElement.getBoundingClientRect();
    this.isDragging.set(false);
    this.dragRect.set(null);

    if (!r || r.width < 8 || r.height < 8 || layer.width <= 0 || layer.height <= 0) {
      return;
    }

    const bbox: [number, number, number, number] = [
      this.round4(r.left / layer.width),
      this.round4(r.top / layer.height),
      this.round4((r.left + r.width) / layer.width),
      this.round4((r.top + r.height) / layer.height),
    ];

    this.manualBboxSelected.emit({
      fieldPath: this.manualSelectFieldPath,
      page: this.currentPage(),
      bbox,
    });
  }

  private async loadPdf(url: string): Promise<void> {
    this.loading.set(true);
    this.loadError.set(null);
    this.loadedUrl = url;

    try {
      this.cancelRender();
      if (this.pdfDoc) {
        await (this.pdfDoc as any).destroy?.();
        this.pdfDoc = null;
      }

      const loadingTask = pdfjsLib.getDocument({ url, withCredentials: false });
      this.pdfDoc = await loadingTask.promise;
      this.totalPages.set(this.pdfDoc.numPages);
      this.currentPage.set(1);
      await this.renderCurrentPage();
    } catch (err: any) {
      this.loadError.set(err?.message || 'Failed to load PDF document.');
    } finally {
      this.loading.set(false);
    }
  }

  private async renderCurrentPage(): Promise<void> {
    if (!this.pdfDoc) return;
    // Allow Angular view to stabilize if canvas is not yet mounted
    await new Promise((r) => setTimeout(r, 0));
    const canvas = this.canvasRef?.nativeElement;
    if (!canvas) return;

    this.cancelRender();
    const page = await this.pdfDoc.getPage(this.currentPage());
    const viewport = page.getViewport({ scale: this.zoom() });
    const ctx = canvas.getContext('2d');
    if (!ctx) return;

    canvas.width = Math.floor(viewport.width);
    canvas.height = Math.floor(viewport.height);
    this.canvasWidth.set(canvas.width);
    this.canvasHeight.set(canvas.height);

    this.renderTask = page.render({ canvasContext: ctx, viewport, canvas });
    try {
      await this.renderTask.promise;
    } catch (err: any) {
      if (err?.name !== 'RenderingCancelledException') {
        console.error('PDF render error:', err);
      }
    }
  }

  private scrollToActiveOverlay(): void {
    if (!this.activeFieldPath || !this.scrollRef) return;
    const active = this.currentPageOverlays.find((o) => o.fieldPath === this.activeFieldPath);
    if (!active) return;

    const container = this.scrollRef.nativeElement;
    const targetY = active.bbox[1] * this.canvasHeight();
    container.scrollTo?.({
      top: Math.max(0, targetY - container.clientHeight * 0.3),
      behavior: 'smooth',
    });
  }

  private cancelRender(): void {
    if (this.renderTask) {
      try {
        this.renderTask.cancel();
      } catch {
        // ignore cancel errors
      }
      this.renderTask = null;
    }
  }

  private round4(v: number): number {
    return Math.max(0, Math.min(1, Math.round(v * 10000) / 10000));
  }
}
