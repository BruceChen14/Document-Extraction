import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { ReviewWorkspaceComponent } from './review-workspace.component';
import { ReviewDetailResponse } from '../../core/models/document.model';

describe('ReviewWorkspaceComponent', () => {
  const mockDetail: ReviewDetailResponse = {
    docId: 'DOC-UI-001',
    sourceType: 'PDF_NATIVE',
    targetSchema: 'SI_V1',
    schemaVersion: '1.0',
    originalFilename: 'si_native_table.pdf',
    status: 'PENDING_REVIEW',
    modelName: 'llama3.1:latest',
    promptVersion: 'SI_V1_PROMPT_1',
    receivedAt: '2026-12-05T00:00:00Z',
    representation: {
      representation_version: '1.0',
      doc_id: 'DOC-UI-001',
      source_type: 'PDF_NATIVE',
      target_schema: 'SI_V1',
      schema_version: '1.0',
      pages: [
        {
          page_num: 1,
          width_points: 595,
          height_points: 842,
          rotation: 0,
          coordinate_system: 'NORMALIZED_TOP_LEFT',
          source_method: 'PDF_NATIVE',
          blocks: [
            {
              block_id: 'P1_B02',
              type: 'text',
              text: 'BOOKING NO: YMLU88776655',
              reading_order: 2,
              bbox: [0.07, 0.09, 0.45, 0.11],
              source_method: 'PDF_NATIVE',
            },
            {
              block_id: 'P1_T1_R3_C1',
              type: 'table_cell',
              text: 'MSCU7654321',
              reading_order: 10,
              bbox: [0.07, 0.32, 0.35, 0.35],
              source_method: 'PDF_NATIVE',
              table_id: 'P1_T1',
              row: 3,
              col: 1,
            },
          ],
        },
      ],
    },
    workingExtraction: {
      schema: 'SI_V1',
      schemaVersion: '1.0',
      bookingNo: {
        rawValue: 'YMLU88776655',
        status: 'PRESENT',
        evidence: [{ blockId: 'P1_B02', quote: 'BOOKING NO: YMLU88776655' }],
      },
      shipper: { rawValue: 'FORMOSA', status: 'PRESENT', evidence: [] },
      consignee: { rawValue: 'PACIFIC', status: 'PRESENT', evidence: [] },
      notifyParty: { rawValue: null, status: 'NOT_FOUND', evidence: [] },
      portOfLoading: { rawValue: 'KAOHSIUNG', status: 'PRESENT', evidence: [] },
      portOfDischarge: { rawValue: 'LOS ANGELES', status: 'PRESENT', evidence: [] },
      totalGrossWeight: { rawValue: null, status: 'NOT_FOUND', evidence: [] },
      containers: {
        status: 'PRESENT',
        items: [
          {
            containerNo: {
              rawValue: 'MSCU7654321',
              status: 'PRESENT',
              evidence: [{ blockId: 'P1_T1_R3_C1', quote: 'MSCU7654321' }],
            },
            isoType: { rawValue: '20GP', status: 'PRESENT', evidence: [] },
            grossWeight: { rawValue: '12400 KGS', status: 'PRESENT', evidence: [] },
          },
        ],
        evidence: [],
      },
    },
    validationIssues: [
      {
        errorCode: 'INVALID_FORMAT_OR_CHECKSUM',
        severity: 'BLOCKING_ERROR',
        fieldPath: 'containers.items[0].containerNo',
        message: 'Bad check digit',
      },
    ],
    reviewAudits: [],
    attachments: [],
  };

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ReviewWorkspaceComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: ActivatedRoute,
          useValue: { paramMap: of(convertToParamMap({ docId: 'DOC-UI-001' })) },
        },
      ],
    }).compileComponents();
  });

  it('should load review detail, build normalized overlays, edit fields as MANUAL, and add/remove containers', () => {
    const fixture = TestBed.createComponent(ReviewWorkspaceComponent);
    const httpMock = TestBed.inject(HttpTestingController);
    fixture.detectChanges();

    const req = httpMock.expectOne('/api/reviews/DOC-UI-001');
    req.flush(mockDetail);
    fixture.detectChanges();

    const comp = fixture.componentInstance;
    expect(comp.blockingErrors().length).toBe(1);
    expect(comp.activeFieldPath()).toBe('containers.items[0].containerNo');
    expect(comp.overlays().length).toBe(2);
    expect(comp.overlays().some((o) => o.hasError && o.fieldPath === 'containers.items[0].containerNo')).toBe(true);

    // Edit containerNo -> marks origin = MANUAL
    const c0 = comp.working()!.containers.items[0];
    comp.onFieldValueChanged(c0.containerNo, 'MSCU7654329');
    expect(c0.containerNo.rawValue).toBe('MSCU7654329');
    expect(c0.containerNo.origin).toBe('MANUAL');

    // Attach Manual PDF Evidence bbox
    comp.onManualPdfBboxSelected({
      fieldPath: 'notifyParty',
      page: 1,
      bbox: [0.05, 0.08, 0.5, 0.12],
    });
    expect(comp.working()!.notifyParty.origin).toBe('MANUAL');
    expect(comp.working()!.notifyParty.evidence.length).toBe(1);
    expect(comp.working()!.notifyParty.evidence[0].page).toBe(1);

    // Add & Remove Container
    comp.addContainer();
    expect(comp.working()!.containers.items.length).toBe(2);
    comp.removeContainer(1);
    expect(comp.working()!.containers.items.length).toBe(1);

    httpMock.verify();
  });
});
