import {
  Component,
  EventEmitter,
  Input,
  OnChanges,
  Output,
  SimpleChanges,
  signal,
} from '@angular/core';
import { CommonModule } from '@angular/common';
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

@Component({
  selector: 'app-email-viewer',
  standalone: true,
  imports: [CommonModule, RouterLink],
  templateUrl: './email-viewer.component.html',
  styleUrl: './email-viewer.component.css',
})
export class EmailViewerComponent implements OnChanges {
  @Input() email: EmailRepresentation | null = null;
  @Input() attachments: ChildDocumentLink[] = [];
  @Input() highlightedBlockIds: string[] = [];
  @Input() manualSelectFieldPath: string | null = null;

  @Output() manualTextSelected = new EventEmitter<ManualEmailSelection>();

  activeTab = signal<'structured' | 'html' | 'quoted' | 'attachments'>('structured');

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['highlightedBlockIds'] && this.highlightedBlockIds.length > 0) {
      this.activeTab.set('structured');
      setTimeout(() => {
        const firstId = this.highlightedBlockIds[0];
        const el = document.getElementById(`email-block-${firstId}`);
        el?.scrollIntoView({ behavior: 'smooth', block: 'center' });
      }, 30);
    }
  }

  get latestTextBlocks(): DocumentBlock[] {
    return (this.email?.blocks ?? []).filter(
      (b) => b.section !== 'QUOTED_HISTORY' && b.type !== 'table_cell'
    );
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

  isHighlighted(blockId: string): boolean {
    return this.highlightedBlockIds.includes(blockId);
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
