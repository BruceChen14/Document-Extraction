import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { ExtractionResultsComponent } from './extraction-results.component';
import { routes } from '../../app.routes';

describe('ExtractionResultsComponent', () => {
  beforeEach(async () => {
    window.localStorage.removeItem('doc_extraction_api_base_url');
    await TestBed.configureTestingModule({
      imports: [ExtractionResultsComponent],
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  it('renders table-column-driven header and child sections from API', () => {
    const fixture = TestBed.createComponent(ExtractionResultsComponent);
    const httpMock = TestBed.inject(HttpTestingController);
    fixture.detectChanges();

    httpMock.expectOne('/api/schemas').flush({
      registryVersion: '1.0',
      schemas: [
        {
          targetSchema: 'DG_REQUEST_V1',
          schemaVersion: '1.0',
          displayName: 'DG Request (Official RPA Tables)',
          maturity: 'STABLE',
          enabled: true,
          headerFieldCount: 5,
          childGroupCount: 4,
        },
      ],
    });

    httpMock
      .expectOne('/api/models?taskId=shipping.document.extract')
      .flush({ registryVersion: '1.0', profiles: [] });

    httpMock
      .expectOne('/api/extraction-results?onlyWithResults=true&page=1&pageSize=150')
      .flush({
        total: 1,
        page: 1,
        pageSize: 150,
        availableTemplateGroups: ['TSL_TEMPLATE_A', 'ZIM_TEMPLATE'],
        availableModelProfiles: ['dg-request-v1-lora-phi4mini-v6-q8', 'dg-request-v1-lora-phi4mini-v5-q8'],
        availableSourceTags: ['round6_zim_unseen_v5'],
        items: [
          {
            docId: 'DOC-20261229-TEST1',
            originalFilename: 'dg_sample.eml',
            sourceType: 'EMAIL',
            targetSchema: 'DG_REQUEST_V1',
            schemaVersion: '1.0',
            status: 'DISPATCHED',
            modelName: 'dg-request-phi4-mini:v3',
            modelProfileId: 'dg-request-v1-lora-phi4mini-v3',
            receivedAt: '2026-12-29T01:00:00Z',
            hasDraft: true,
            hasFinal: true,
            hasProjectedTables: true,
            projectedHeaderTable: 'POWER_AUTOMATE_DGREQUEST_HEADER',
            projectedHeaderPk: '12',
            blockingErrorCount: 0,
            warningCount: 0,
            headerPreview: { REQUEST_REF: 'BK999001' },
            childCounts: { goods: 1 },
          },
        ],
      });

    httpMock
      .expectOne('/api/extraction-results/DOC-20261229-TEST1?includeRepresentation=true')
      .flush({
        docId: 'DOC-20261229-TEST1',
        originalFilename: 'dg_sample.eml',
        sourceType: 'EMAIL',
        targetSchema: 'DG_REQUEST_V1',
        schemaVersion: '1.0',
        schemaDisplayName: 'DG Request (Official RPA Tables)',
        status: 'DISPATCHED',
        modelName: 'dg-request-phi4-mini:v3',
        modelProfileId: 'dg-request-v1-lora-phi4mini-v3',
        receivedAt: '2026-12-29T01:00:00Z',
        hasDraft: true,
        hasFinal: true,
        hasProjectedTables: true,
        headerTargetTable: 'POWER_AUTOMATE_DGREQUEST_HEADER',
        projectedHeaderPk: '12',
        validationIssues: [],
        taskExecutions: [],
        tables: [
          {
            tableName: 'POWER_AUTOMATE_DGREQUEST_HEADER',
            role: 'HEADER',
            groupKey: 'header',
            displayLabel: 'Header',
            required: true,
            columns: [
              {
                columnName: 'REQUEST_REF',
                sqlType: 'TEXT',
                nullable: false,
                fieldKey: 'bookingRef',
                label: 'Booking Ref No.',
                dataType: 'string',
                required: true,
                isPrimaryKey: false,
                isForeignKey: false,
                isSequence: false,
                isConstant: false,
                isMapped: true,
                isRawColumn: false,
              },
            ],
            modelRows: [
              {
                rowIndex: 1,
                cells: {
                  REQUEST_REF: {
                    columnName: 'REQUEST_REF',
                    fieldKey: 'bookingRef',
                    fieldPath: 'bookingRef',
                    value: 'BK999001',
                    status: 'PRESENT',
                    origin: 'MODEL',
                    changedFromModel: false,
                    evidence: [{ blockId: 'email_p1', quote: 'Booking: BK999001' }],
                    issues: [],
                  },
                },
              },
            ],
            finalRows: [],
            projectedDbRows: [{ REQUEST_KEY_NO: 12, REQUEST_REF: 'BK999001' }],
          },
          {
            tableName: 'POWER_AUTOMATE_DGREQUEST_GOODS',
            role: 'CHILD',
            groupKey: 'goods',
            displayLabel: 'Dangerous Goods',
            required: true,
            columns: [
              {
                columnName: 'REQUEST_UNNO',
                sqlType: 'TEXT',
                nullable: false,
                fieldKey: 'unNo',
                label: 'UN No.',
                dataType: 'string',
                required: true,
                isPrimaryKey: false,
                isForeignKey: false,
                isSequence: false,
                isConstant: false,
                isMapped: true,
                isRawColumn: false,
              },
            ],
            modelRows: [
              {
                rowIndex: 1,
                cells: {
                  REQUEST_UNNO: {
                    columnName: 'REQUEST_UNNO',
                    fieldKey: 'unNo',
                    fieldPath: 'goods.items[0].unNo',
                    value: '2794',
                    status: 'PRESENT',
                    origin: 'MODEL',
                    changedFromModel: false,
                    evidence: [{ blockId: 'email_p2', quote: 'UN 2794' }],
                    issues: [],
                  },
                },
              },
            ],
            finalRows: [],
            projectedDbRows: [{ REQUEST_KEY_NO: 12, REQUEST_SEQ: 1, REQUEST_UNNO: '2794' }],
          },
        ],
      });

    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('POWER_AUTOMATE_DGREQUEST_HEADER');
    expect(el.textContent).toContain('REQUEST_REF');
    expect(el.textContent).toContain('BK999001');
    expect(el.textContent).toContain('POWER_AUTOMATE_DGREQUEST_GOODS');
    expect(el.textContent).toContain('REQUEST_UNNO');
    expect(el.textContent).toContain('2794');
    httpMock.verify();
  });
});
