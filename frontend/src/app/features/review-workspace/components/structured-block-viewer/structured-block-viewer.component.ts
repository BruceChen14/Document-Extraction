import { Component, computed, input, output } from '@angular/core';
import { CommonModule } from '@angular/common';
import { DocumentBlock, PageRepresentation } from '../../../../core/models/document.model';

export interface ManualBlockSelection {
  fieldPath: string;
  blockId: string;
  quote: string;
}

interface StructuredSection {
  kind: 'paragraph' | 'table';
  block?: DocumentBlock;
  tableId?: string;
  rows?: { rowNum: number; cells: DocumentBlock[] }[];
}

@Component({
  selector: 'app-structured-block-viewer',
  standalone: true,
  imports: [CommonModule],
  template: `
    <div class="block-viewer card">
      <div class="viewer-toolbar">
        <strong>📄 Structured Document Viewer ({{ sourceLabel() }})</strong>
        @if (manualSelectFieldPath(); as targetField) {
          <span class="pick-banner">✋ Click any paragraph or table cell to attach evidence to <strong>{{ targetField }}</strong></span>
        }
      </div>

      <div class="viewer-body">
        @if (sections().length === 0) {
          <div class="empty">No structured blocks available.</div>
        } @else {
          @for (sec of sections(); track $index) {
            @if (sec.kind === 'paragraph' && sec.block) {
              @let blk = sec.block;
              <div
                class="doc-paragraph"
                [class.highlighted]="isHighlighted(blk.block_id)"
                [class.pickable]="!!manualSelectFieldPath()"
                (click)="onBlockClicked(blk)"
              >
                <span class="blk-tag mono">{{ blk.block_id }}</span>
                <span class="blk-text">{{ blk.text }}</span>
              </div>
            } @else if (sec.kind === 'table' && sec.rows) {
              <div class="doc-table-wrap">
                <div class="table-caption mono">Table {{ sec.tableId }}</div>
                <table class="doc-table">
                  <tbody>
                    @for (row of sec.rows; track row.rowNum) {
                      <tr>
                        @for (cell of row.cells; track cell.block_id) {
                          <td
                            [attr.colspan]="cell.colspan || 1"
                            [class.highlighted]="isHighlighted(cell.block_id)"
                            [class.pickable]="!!manualSelectFieldPath()"
                            (click)="onBlockClicked(cell)"
                          >
                            <div class="cell-id mono">{{ cell.block_id }}</div>
                            <div>{{ cell.text }}</div>
                          </td>
                        }
                      </tr>
                    }
                  </tbody>
                </table>
              </div>
            }
          }
        }
      </div>
    </div>
  `,
  styles: [`
    .block-viewer { display: flex; flex-direction: column; height: 100%; overflow: hidden; }
    .viewer-toolbar { display: flex; justify-content: space-between; align-items: center; gap: 10px; padding: 10px 14px; border-bottom: 1px solid var(--border); background: var(--bg-subtle); font-size: 13px; }
    .pick-banner { background: #fef3c7; border: 1px solid #f59e0b; color: #92400e; padding: 3px 8px; border-radius: 5px; font-size: 12px; }
    .viewer-body { flex: 1; overflow-y: auto; padding: 14px; display: flex; flex-direction: column; gap: 8px; }
    .doc-paragraph { display: flex; gap: 10px; padding: 8px 10px; border: 1px solid var(--border); border-radius: 6px; background: #fff; font-size: 13px; line-height: 1.45; }
    .doc-paragraph.highlighted, .doc-table td.highlighted { background: #dbeafe; border-color: #2563eb; box-shadow: inset 0 0 0 1px #2563eb; }
    .doc-paragraph.pickable, .doc-table td.pickable { cursor: crosshair; }
    .doc-paragraph.pickable:hover, .doc-table td.pickable:hover { background: #fef9c3; }
    .blk-tag { font-size: 11px; color: var(--text-muted); white-space: nowrap; padding-top: 1px; }
    .doc-table-wrap { margin: 6px 0; overflow-x: auto; }
    .table-caption { font-size: 11px; color: var(--text-secondary); margin-bottom: 4px; }
    .doc-table { width: 100%; border-collapse: collapse; font-size: 12px; }
    .doc-table td { border: 1px solid var(--border-strong); padding: 6px 8px; vertical-align: top; background: #fff; }
    .cell-id { font-size: 10px; color: var(--text-muted); margin-bottom: 2px; }
    .empty { color: var(--text-secondary); padding: 24px; text-align: center; }
  `],
})
export class StructuredBlockViewerComponent {
  pages = input<PageRepresentation[]>([]);
  sourceLabel = input<string>('DOCX');
  highlightedBlockIds = input<string[]>([]);
  manualSelectFieldPath = input<string | null>(null);
  manualBlockSelected = output<ManualBlockSelection>();

  sections = computed<StructuredSection[]>(() => {
    const allBlocks: DocumentBlock[] = [];
    for (const p of this.pages() ?? []) {
      for (const b of p.blocks ?? []) {
        allBlocks.push(b);
      }
    }
    allBlocks.sort((a, b) => a.reading_order - b.reading_order);

    const tableMap = new Map<string, DocumentBlock[]>();
    for (const b of allBlocks) {
      if (b.type === 'table_cell' && b.table_id) {
        const arr = tableMap.get(b.table_id) ?? [];
        arr.push(b);
        tableMap.set(b.table_id, arr);
      }
    }

    const result: StructuredSection[] = [];
    const emittedTables = new Set<string>();

    for (const b of allBlocks) {
      if (b.type === 'table_cell' && b.table_id) {
        if (emittedTables.has(b.table_id)) continue;
        emittedTables.add(b.table_id);

        const cells = tableMap.get(b.table_id) ?? [];
        const rowsMap = new Map<number, DocumentBlock[]>();
        for (const c of cells) {
          const r = c.row ?? 0;
          const rowArr = rowsMap.get(r) ?? [];
          rowArr.push(c);
          rowsMap.set(r, rowArr);
        }
        const rows = [...rowsMap.entries()]
          .sort((a, bRow) => a[0] - bRow[0])
          .map(([rowNum, rowCells]) => ({
            rowNum,
            cells: rowCells.sort((x, y) => (x.col ?? 0) - (y.col ?? 0)),
          }));

        result.push({ kind: 'table', tableId: b.table_id, rows });
      } else {
        result.push({ kind: 'paragraph', block: b });
      }
    }

    return result;
  });

  isHighlighted(blockId: string): boolean {
    return this.highlightedBlockIds().includes(blockId);
  }

  onBlockClicked(block: DocumentBlock): void {
    const targetField = this.manualSelectFieldPath();
    if (!targetField) return;
    this.manualBlockSelected.emit({
      fieldPath: targetField,
      blockId: block.block_id,
      quote: block.text,
    });
  }
}
