import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';
import { ApiConfigService } from './api-config.service';
import {
  ApproveReviewResponse,
  AutoApprovalAuditSampleResponse,
  DocumentDetailResponse,
  DocumentListResponse,
  DocumentRepresentation,
  DocumentSchemaSpec,
  DryRunTableExtractionResponse,
  ExtractionResultListResponse,
  GenericDraftExtraction,
  MetricsFieldsResponse,
  MetricsOverviewResponse,
  MetricsQualityResponse,
  ModelListResponse,
  OutboxMessageDto,
  ReviewDetailResponse,
  ReviewQueueItem,
  SaveReviewDraftResponse,
  SchemaListResponse,
  TableDrivenExtractionResult,
} from '../models/document.model';

@Injectable({ providedIn: 'root' })
export class ApiService {
  private readonly http = inject(HttpClient);
  private readonly apiConfig = inject(ApiConfigService);

  private get baseUrl(): string {
    return this.apiConfig.apiBaseUrl();
  }

  getHealth(): Observable<{ status: string; database: string; timestamp: string }> {
    return this.http.get<{ status: string; database: string; timestamp: string }>(
      `${this.baseUrl}/health`
    );
  }

  // ---- Schemas (V2 Schema Registry) ----
  listSchemas(includeDisabled = false): Observable<SchemaListResponse> {
    const params = includeDisabled ? new HttpParams().set('includeDisabled', 'true') : undefined;
    return this.http.get<SchemaListResponse>(`${this.baseUrl}/schemas`, { params });
  }

  getSchemaSpec(targetSchema: string, schemaVersion?: string): Observable<DocumentSchemaSpec> {
    let params = new HttpParams();
    if (schemaVersion) params = params.set('schemaVersion', schemaVersion);
    return this.http.get<DocumentSchemaSpec>(
      `${this.baseUrl}/schemas/${encodeURIComponent(targetSchema)}`,
      { params }
    );
  }

  // ---- Model Registry & Table-Driven Extraction Results ----
  listModels(filters?: {
    taskId?: string;
    targetSchema?: string;
    status?: string;
  }): Observable<ModelListResponse> {
    let params = new HttpParams();
    if (filters?.taskId) params = params.set('taskId', filters.taskId);
    if (filters?.targetSchema) params = params.set('targetSchema', filters.targetSchema);
    if (filters?.status) params = params.set('status', filters.status);
    return this.http.get<ModelListResponse>(`${this.baseUrl}/models`, { params });
  }

  listExtractionResults(filters?: {
    targetSchema?: string;
    status?: string;
    modelProfileId?: string;
    templateGroup?: string;
    ingestionSource?: string;
    requiredModels?: string[];
    goodsMode?: string;
    sourceTag?: string;
    search?: string;
    onlyWithResults?: boolean;
    onlyMultiModel?: boolean;
    page?: number;
    pageSize?: number;
  }): Observable<ExtractionResultListResponse> {
    let params = new HttpParams();
    if (filters?.targetSchema) params = params.set('targetSchema', filters.targetSchema);
    if (filters?.status) params = params.set('status', filters.status);
    if (filters?.modelProfileId) params = params.set('modelProfileId', filters.modelProfileId);
    if (filters?.templateGroup) params = params.set('templateGroup', filters.templateGroup);
    if (filters?.ingestionSource) params = params.set('ingestionSource', filters.ingestionSource);
    if (filters?.requiredModels && filters.requiredModels.length > 0) {
      params = params.set('requiredModels', filters.requiredModels.join(','));
    }
    if (filters?.goodsMode) params = params.set('goodsMode', filters.goodsMode);
    if (filters?.sourceTag) params = params.set('sourceTag', filters.sourceTag);
    if (filters?.search?.trim()) params = params.set('search', filters.search.trim());
    if (filters?.onlyWithResults !== undefined) {
      params = params.set('onlyWithResults', String(filters.onlyWithResults));
    }
    if (filters?.onlyMultiModel) {
      params = params.set('onlyMultiModel', 'true');
    }
    if (filters?.page) params = params.set('page', filters.page.toString());
    if (filters?.pageSize) params = params.set('pageSize', filters.pageSize.toString());
    return this.http.get<ExtractionResultListResponse>(`${this.baseUrl}/extraction-results`, { params });
  }

  getExtractionResultDetail(
    docId: string,
    includeRepresentation = true
  ): Observable<TableDrivenExtractionResult> {
    const params = new HttpParams().set('includeRepresentation', String(includeRepresentation));
    return this.http.get<TableDrivenExtractionResult>(
      `${this.baseUrl}/extraction-results/${encodeURIComponent(docId)}`,
      { params }
    );
  }

  dryRunModelExtraction(
    docId: string,
    modelProfileOverride?: string
  ): Observable<DryRunTableExtractionResponse> {
    return this.http.post<DryRunTableExtractionResponse>(
      `${this.baseUrl}/extraction-results/${encodeURIComponent(docId)}/dry-run`,
      { modelProfileOverride: modelProfileOverride || null }
    );
  }

  // ---- Documents ----
  listDocuments(filters?: {
    status?: string;
    sourceType?: string;
    targetSchema?: string;
    page?: number;
    pageSize?: number;
  }): Observable<DocumentListResponse> {
    let params = new HttpParams();
    if (filters?.status) params = params.set('status', filters.status);
    if (filters?.sourceType) params = params.set('sourceType', filters.sourceType);
    if (filters?.targetSchema) params = params.set('targetSchema', filters.targetSchema);
    if (filters?.page) params = params.set('page', filters.page.toString());
    if (filters?.pageSize) params = params.set('pageSize', filters.pageSize.toString());
    return this.http.get<DocumentListResponse>(`${this.baseUrl}/documents`, { params });
  }

  getDocument(docId: string): Observable<DocumentDetailResponse> {
    return this.http.get<DocumentDetailResponse>(`${this.baseUrl}/documents/${encodeURIComponent(docId)}`);
  }

  getRepresentation(docId: string): Observable<DocumentRepresentation> {
    return this.http.get<DocumentRepresentation>(
      `${this.baseUrl}/documents/${encodeURIComponent(docId)}/representation`
    );
  }

  getDerivedText(docId: string): Observable<string> {
    return this.http.get(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/derived-text`, {
      responseType: 'text',
    });
  }

  getSourceUrl(docId: string): string {
    return `${this.baseUrl}/documents/${encodeURIComponent(docId)}/source`;
  }

  uploadDocument(
    file: File,
    targetSchema = 'SI_V1',
    schemaVersion = '1.0',
    idempotencyKey?: string
  ): Observable<{ docId: string; status: string; isDuplicate: boolean }> {
    const form = new FormData();
    form.append('File', file);
    form.append('TargetSchema', targetSchema);
    form.append('SchemaVersion', schemaVersion);
    const headers: Record<string, string> = {};
    if (idempotencyKey?.trim()) {
      headers['Idempotency-Key'] = idempotencyKey.trim();
    }
    return this.http.post<{ docId: string; status: string; isDuplicate: boolean }>(
      `${this.baseUrl}/documents/upload`,
      form,
      { headers }
    );
  }

  parseDocument(docId: string): Observable<any> {
    return this.http.post(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/parse`, null);
  }

  extractDocument(docId: string, model?: string, useFewShot = true): Observable<any> {
    let params = new HttpParams().set('useFewShot', String(useFewShot));
    if (model) params = params.set('model', model);
    return this.http.post(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/extract`, null, {
      params,
    });
  }

  validateDocument(docId: string): Observable<any> {
    return this.http.post(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/validate`, null);
  }

  retryDocument(docId: string): Observable<any> {
    return this.http.post(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/retry`, null);
  }

  classifyDocument(docId: string): Observable<any> {
    return this.http.post(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/classify`, null);
  }

  reclassifyDocument(
    docId: string,
    targetSchema: string,
    reviewer: string,
    autoExtract = true
  ): Observable<any> {
    return this.http.post(`${this.baseUrl}/documents/${encodeURIComponent(docId)}/reclassify`, {
      targetSchema,
      reviewer,
      autoExtract,
    });
  }

  // ---- Reviews ----
  getReviewQueue(): Observable<ReviewQueueItem[]> {
    return this.http.get<ReviewQueueItem[]>(`${this.baseUrl}/reviews`);
  }

  getReviewDetail(docId: string): Observable<ReviewDetailResponse> {
    return this.http.get<ReviewDetailResponse>(`${this.baseUrl}/reviews/${encodeURIComponent(docId)}`);
  }

  saveReviewDraft(
    docId: string,
    workingExtraction: GenericDraftExtraction,
    reviewer: string,
    note?: string
  ): Observable<SaveReviewDraftResponse> {
    return this.http.put<SaveReviewDraftResponse>(
      `${this.baseUrl}/reviews/${encodeURIComponent(docId)}/draft`,
      { workingExtraction, reviewer, note }
    );
  }

  approveReview(
    docId: string,
    finalExtraction: GenericDraftExtraction,
    reviewer: string,
    acknowledgedWarnings: string[],
    reviewNote?: string
  ): Observable<ApproveReviewResponse> {
    return this.http.post<ApproveReviewResponse>(
      `${this.baseUrl}/reviews/${encodeURIComponent(docId)}/approve`,
      { finalExtraction, reviewer, acknowledgedWarnings, reviewNote }
    );
  }

  rejectReview(docId: string, reason: string, reviewer: string): Observable<any> {
    return this.http.post(`${this.baseUrl}/reviews/${encodeURIComponent(docId)}/reject`, {
      reason,
      reviewer,
    });
  }

  // ---- Outbox / Output ----
  listOutbox(filters?: { docId?: string; status?: string }): Observable<{
    mode: string;
    exportPath?: string | null;
    retryLimit: number;
    total: number;
    items: OutboxMessageDto[];
  }> {
    let params = new HttpParams();
    if (filters?.docId) params = params.set('docId', filters.docId);
    if (filters?.status) params = params.set('status', filters.status);
    return this.http.get<any>(`${this.baseUrl}/outbox`, { params });
  }

  dispatchOutboxNow(): Observable<any> {
    return this.http.post(`${this.baseUrl}/outbox/dispatch-now`, null);
  }

  retryOutboxMessage(outboxId: number): Observable<OutboxMessageDto> {
    return this.http.post<OutboxMessageDto>(`${this.baseUrl}/outbox/${outboxId}/retry`, null);
  }

  // ---- Metrics & Sampling Audit ----
  getMetricsOverview(filters?: {
    from?: string;
    to?: string;
    targetSchema?: string;
  }): Observable<MetricsOverviewResponse> {
    return this.http.get<MetricsOverviewResponse>(`${this.baseUrl}/metrics/overview`, {
      params: this.buildMetricsParams(filters),
    });
  }

  getMetricsQuality(filters?: {
    from?: string;
    to?: string;
    targetSchema?: string;
  }): Observable<MetricsQualityResponse> {
    return this.http.get<MetricsQualityResponse>(`${this.baseUrl}/metrics/quality`, {
      params: this.buildMetricsParams(filters),
    });
  }

  getMetricsFields(filters?: {
    from?: string;
    to?: string;
    targetSchema?: string;
  }): Observable<MetricsFieldsResponse> {
    return this.http.get<MetricsFieldsResponse>(`${this.baseUrl}/metrics/fields`, {
      params: this.buildMetricsParams(filters),
    });
  }

  getAutoApprovalAuditSample(
    rate = 0.05,
    limit = 20,
    targetSchema?: string
  ): Observable<AutoApprovalAuditSampleResponse> {
    let params = new HttpParams().set('rate', rate.toString()).set('limit', limit.toString());
    if (targetSchema?.trim()) params = params.set('targetSchema', targetSchema.trim());
    return this.http.get<AutoApprovalAuditSampleResponse>(`${this.baseUrl}/metrics/audit-sample`, { params });
  }

  submitAutoApprovalAudit(
    docId: string,
    payload: { isCorrect: boolean; reviewer?: string; incorrectFields?: string[]; note?: string }
  ): Observable<any> {
    return this.http.post(`${this.baseUrl}/metrics/audit-sample/${encodeURIComponent(docId)}`, payload);
  }

  private buildMetricsParams(filters?: { from?: string; to?: string; targetSchema?: string }): HttpParams {
    let params = new HttpParams();
    if (filters?.from?.trim()) params = params.set('from', filters.from.trim());
    if (filters?.to?.trim()) params = params.set('to', filters.to.trim());
    if (filters?.targetSchema?.trim()) params = params.set('targetSchema', filters.targetSchema.trim());
    return params;
  }
}
