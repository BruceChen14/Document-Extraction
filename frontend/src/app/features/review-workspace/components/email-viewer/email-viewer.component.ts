import {
  Component,
  ElementRef,
  EventEmitter,
  Input,
  OnChanges,
  Output,
  SimpleChanges,
  ViewChild,
  signal,
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import {
  ChildDocumentLink,
  DocumentBlock,
  EmailRepresentation,
} from '../../../../core/models/document.model';

export interface ManualEmailSelection {
  fieldPath: string;
  blockId?: string;
  quote: string;
}

export interface ParsedLineParts {
  isDivider: boolean;
  label?: string;
  value?: string;
  plain?: string;
}

@Component({
  selector: 'app-email-viewer',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  templateUrl: './email-viewer.component.html',
  styleUrl: './email-viewer.component.css',
})
export class EmailViewerComponent implements OnChanges {
  @Input() email: EmailRepresentation | null = null;
  @Input() attachments: ChildDocumentLink[] = [];
  @Input() highlightedBlockIds: string[] = [];
  @Input() focusBlockRequest: { blockId: string; nonce: number } | null = null;
  @Input() manualSelectFieldPath: string | null = null;

  @Output() manualTextSelected = new EventEmitter<ManualEmailSelection>();

  @ViewChild('emailContent') emailContentRef?: ElementRef<HTMLDivElement>;

  activeTab = signal<'structured' | 'html' | 'quoted' | 'attachments'>('structured');
  searchQuery = signal('');
  focusedBlockId = signal<string | null>(null);
  private focusTimer: ReturnType<typeof setTimeout> | null = null;

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['focusBlockRequest'] && this.focusBlockRequest?.blockId) {
      this.scrollToBlock(this.focusBlockRequest.blockId, true);
      return;
    }

    if (changes['highlightedBlockIds'] && this.highlightedBlockIds.length > 0) {
      this.scrollToBlock(this.highlightedBlockIds[0], false);
    }
  }

  private scrollToBlock(blockId: string, emphasize: boolean): void {
    const isQuoted = this.quotedBlocks.some((b) => b.block_id === blockId);
    this.activeTab.set(isQuoted ? 'quoted' : 'structured');

    // Clear search filter if the target block is currently hidden by search
    if (!isQuoted && this.searchQuery().trim()) {
      const visible = this.latestTextBlocks.some((b) => b.block_id === blockId);
      if (!visible) {
        this.searchQuery.set('');
      }
    }

    if (emphasize) {
      this.focusedBlockId.set(null);
      setTimeout(() => this.focusedBlockId.set(blockId), 10);
      if (this.focusTimer) clearTimeout(this.focusTimer);
      this.focusTimer = setTimeout(() => this.focusedBlockId.set(null), 2200);
    }

    setTimeout(() => {
      const container = this.emailContentRef?.nativeElement;
      const el = document.getElementById(`email-block-${blockId}`);
      if (container && el) {
        const cRect = container.getBoundingClientRect();
        const eRect = el.getBoundingClientRect();
        const targetTop =
          container.scrollTop + (eRect.top - cRect.top) - cRect.height / 2 + eRect.height / 2;
        container.scrollTo({ top: Math.max(0, targetTop), behavior: 'smooth' });
      }
    }, 35);
  }

  get latestTextBlocks(): DocumentBlock[] {
    const all = (this.email?.blocks ?? []).filter(
      (b) => b.section !== 'QUOTED_HISTORY' && b.type !== 'table_cell'
    );
    const q = this.searchQuery().trim().toLowerCase();
    if (!q) return all;
    return all.filter(
      (b) =>
        (b.text || '').toLowerCase().includes(q) ||
        (b.block_id || '').toLowerCase().includes(q)
    );
  }

  get totalLatestBlockCount(): number {
    return (this.email?.blocks ?? []).filter(
      (b) => b.section !== 'QUOTED_HISTORY' && b.type !== 'table_cell'
    ).length;
  }

  get latestTables(): { tableId: string; rows: DocumentBlock[][] }[] {
    const cells = (this.email?.blocks ?? []).filter(
      (b) => b.section !== 'QUOTED_HISTORY' && b.type === 'table_cell' && b.table_id
    );
    const byTable = new Map<string, DocumentBlock[]>();
    for (const c of cells) {
      const tid = c.table_id!;
      if (!byTable.has(tid)) byTable.set(tid, []);
      byTable.get(tid)!.push(c);
    }

    const result: { tableId: string; rows: DocumentBlock[][] }[] = [];
    for (const [tableId, tableCells] of byTable.entries()) {
      const byRow = new Map<number, DocumentBlock[]>();
      for (const c of tableCells) {
        const r = c.row ?? 0;
        if (!byRow.has(r)) byRow.set(r, []);
        byRow.get(r)!.push(c);
      }
      const sortedRows = [...byRow.entries()]
        .sort((a, b) => a[0] - b[0])
        .map(([, rowCells]) => rowCells.sort((a, b) => (a.col ?? 0) - (b.col ?? 0)));
      result.push({ tableId, rows: sortedRows });
    }
    return result;
  }

  get quotedBlocks(): DocumentBlock[] {
    return (this.email?.blocks ?? []).filter((b) => b.section === 'QUOTED_HISTORY');
  }

  shortBlockId(blockId: string): string {
    return blockId.replace(/^E_BODY_/, '').replace(/^E_QUOTE_/, 'Q_');
  }

  parseLine(text: string): ParsedLineParts {
    const trimmed = (text || '').trim();
    if (/^[-=_*]{6,}$/.test(trimmed)) {
      return { isDivider: true };
    }
    // Match structured key: value lines (e.g. "01: Booking No : 220BK6005026" or "15. Flash point : 59℃")
    const numberedKv = /^(\d{1,2}\s*[:.]\s*[^:]{2,48}?)\s*:\s*(.*)$/.exec(trimmed);
    if (numberedKv) {
      return { isDivider: false, label: numberedKv[1].trim(), value: numberedKv[2].trim() };
    }
    const simpleKv = /^([A-Za-z][A-Za-z0-9 /\-().]{1,36}?)\s*:\s*(.*)$/.exec(trimmed);
    if (simpleKv && !trimmed.toLowerCase().startsWith('http')) {
      return { isDivider: false, label: simpleKv[1].trim(), value: simpleKv[2].trim() };
    }
    return { isDivider: false, plain: trimmed };
  }

  isHighlighted(blockId: string): boolean {
    return this.highlightedBlockIds.includes(blockId) || this.focusedBlockId() === blockId;
  }

  isFocused(blockId: string): boolean {
    return this.focusedBlockId() === blockId;
  }

  captureWindowSelection(): void {
    if (!this.manualSelectFieldPath) return;
    const sel = window.getSelection()?.toString()?.trim();
    if (!sel) return;
    this.manualTextSelected.emit({
      fieldPath: this.manualSelectFieldPath,
      quote: sel,
    });
  }

  selectBlockAsManual(block: DocumentBlock): void {
    if (!this.manualSelectFieldPath) return;
    this.manualTextSelected.emit({
      fieldPath: this.manualSelectFieldPath,
      blockId: block.block_id,
      quote: block.text,
    });
  }
}
