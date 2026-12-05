import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { MetricsDashboardComponent } from './metrics-dashboard.component';
import { ApiService } from '../../core/services/api.service';

describe('MetricsDashboardComponent', () => {
  it('renders KPI overview, Wilson CI insufficient sample warning, and field accuracy', async () => {
    const apiStub = {
      getMetricsOverview: () =>
        of({
          ingestionCount: 10,
          parseAttemptCount: 10,
          parseSuccessCount: 9,
          parseSuccessRate: 0.9,
          extractionAttemptCount: 9,
          extractionSuccessCount: 9,
          extractionSuccessRate: 1.0,
          decidedDocumentCount: 9,
          autoApprovedCount: 5,
          autoApprovalCoverage: 0.5556,
          humanReviewCount: 4,
          humanReviewRate: 0.4444,
          humanApprovedCount: 3,
          pendingReviewCount: 1,
          processingFailedCount: 1,
          rejectedCount: 0,
          dispatchPendingCount: 0,
          dispatchedCount: 8,
          dispatchAttemptCount: 8,
          dispatchSuccessCount: 8,
          dispatchDeadLetterCount: 0,
          dispatchSuccessRate: 1.0,
          statusBreakdown: { DISPATCHED: 8, PENDING_REVIEW: 1, PROCESSING_FAILED: 1 },
        }),
      getMetricsQuality: () =>
        of({
          autoApprovedTotalCount: 5,
          autoApprovalSampleAuditedCount: 2,
          autoApprovalAuditPassCount: 2,
          autoApprovalAuditFailCount: 0,
          autoApprovalPrecision: 1.0,
          precisionWilsonLower95: 0.3424,
          precisionWilsonUpper95: 1.0,
          minimumSampleSizeForConfidence: 20,
          precisionSampleStatus: 'INSUFFICIENT_SAMPLE',
          precisionNote: '目前抽檢樣本僅 2 筆（樣本不足）',
          exactMatchEvaluatedCount: 5,
          exactMatchCount: 4,
          exactMatchRate: 0.8,
          humanReviewedEvaluatedCount: 3,
          humanReviewedExactMatchCount: 2,
          humanReviewedExactMatchRate: 0.6667,
          exactMatchPopulationNote: 'Combined population',
          evidenceEvaluatedFieldCount: 40,
          evidenceValidFieldCount: 38,
          evidenceValidityRate: 0.95,
        }),
      getMetricsFields: () =>
        of({
          evaluatedDocumentCount: 5,
          fields: [
            {
              fieldName: 'bookingNo',
              evaluatedCount: 5,
              matchedCount: 5,
              accuracyRate: 1.0,
              validationIssueCount: 0,
              topErrorCodes: [],
            },
          ],
        }),
      getAutoApprovalAuditSample: () =>
        of({
          requestedSampleRate: 0.05,
          totalAutoApprovedCount: 5,
          targetSampleCount: 1,
          auditedCount: 2,
          pendingAuditCount: 0,
          candidates: [],
        }),
    };

    await TestBed.configureTestingModule({
      imports: [MetricsDashboardComponent],
      providers: [provideRouter([]), { provide: ApiService, useValue: apiStub }],
    }).compileComponents();

    const fixture = TestBed.createComponent(MetricsDashboardComponent);
    fixture.detectChanges();
    await fixture.whenStable();

    const text = fixture.nativeElement.textContent as string;
    expect(text).toContain('Metrics & Quality Baseline');
    expect(text).toContain('樣本不足');
    expect(text).toContain('bookingNo');
    expect(text).toContain('55.6%');
  });
});
