export type ExtractionFieldStatus = 'PRESENT' | 'NOT_FOUND' | 'UNREADABLE' | 'AMBIGUOUS';

export interface EvidenceItem {
  blockId?: string | null;
  quote?: string | null;
  page?: number | null;
  bbox?: number[] | null;
}

export interface ExtractionField {
  rawValue: string | null;
  status: ExtractionFieldStatus;
  origin?: 'MODEL' | 'MANUAL';
  evidence: EvidenceItem[];
}

export interface ChildGroupDraft {
  status: ExtractionFieldStatus;
  items: Record<string, ExtractionField>[];
  evidence: EvidenceItem[];
}

export interface GenericDraftExtraction {
  schema: string;
  schemaVersion: string;
  [key: string]: any;
}

export interface SchemaFieldSpec {
  key: string;
  label: string;
  description?: string | null;
  dataType: string;
  required: boolean;
  regex?: string | null;
  allowedValues?: string[] | null;
  column?: string | null;
  rawColumn?: string | null;
}

export interface SchemaChildGroupSpec {
  key: string;
  label: string;
  targetTable?: string | null;
  foreignKeyColumn?: string | null;
  parentKeySource?: string | null;
  lineNoColumn?: string | null;
  required: boolean;
  fields: SchemaFieldSpec[];
}

export interface SchemaHeaderSpec {
  targetTable?: string | null;
  fields: SchemaFieldSpec[];
}

export interface DocumentSchemaSpec {
  targetSchema: string;
  schemaVersion: string;
  displayName: string;
  description?: string | null;
  maturity: string;
  enabled: boolean;
  header: SchemaHeaderSpec;
  childGroups: SchemaChildGroupSpec[];
}

export interface SchemaSummaryItem {
  targetSchema: string;
  schemaVersion: string;
  displayName: string;
  description?: string | null;
  maturity: string;
  enabled: boolean;
  headerTargetTable?: string | null;
  headerFieldCount: number;
  childGroupCount: number;
}

export interface SchemaListResponse {
  registryVersion: string;
  schemas: SchemaSummaryItem[];
  loadErrors?: { targetSchema: string; packDirectory: string; errorMessage: string }[];
}

export interface ContainerDraftItem {
  containerNo: ExtractionField;
  isoType: ExtractionField;
  grossWeight: ExtractionField;
}

export interface SiV1DraftExtraction extends GenericDraftExtraction {
  schema: string;
  schemaVersion: string;
  bookingNo: ExtractionField;
  shipper: ExtractionField;
  consignee: ExtractionField;
  notifyParty: ExtractionField;
  portOfLoading: ExtractionField;
  portOfDischarge: ExtractionField;
  totalGrossWeight: ExtractionField;
  containers: {
    status: ExtractionFieldStatus;
    items: ContainerDraftItem[];
    evidence: EvidenceItem[];
  };
}

export interface ValidationIssue {
  errorCode: string;
  severity: 'BLOCKING_ERROR' | 'WARNING' | 'INFO';
  fieldPath: string;
  message: string;
  rawValue?: string | null;
}

export interface DocumentBlock {
  block_id: string;
  type: 'text' | 'table_cell' | 'header' | 'image_caption';
  text: string;
  reading_order: number;
  bbox?: number[] | null;
  polygon?: number[][] | null;
  source_method: string;
  ocr_confidence?: number | null;
  table_id?: string | null;
  row?: number | null;
  col?: number | null;
  rowspan?: number | null;
  colspan?: number | null;
  dom_path?: string | null;
  section?: 'LATEST_BODY' | 'QUOTED_HISTORY' | null;
}

export interface PageRepresentation {
  page_num: number;
  width_points: number;
  height_points: number;
  rotation: number;
  coordinate_system: string;
  source_method: string;
  blocks: DocumentBlock[];
}

export interface EmailHeaders {
  subject?: string | null;
  from_address?: string | null;
  to_addresses: string[];
  cc_addresses: string[];
  sent_date?: string | null;
  message_id?: string | null;
}

export interface EmailRepresentation {
  headers: EmailHeaders;
  latest_body_text: string;
  quoted_history_text: string;
  sanitized_html?: string | null;
  blocks: DocumentBlock[];
}

export interface DocumentRepresentation {
  representation_version: string;
  doc_id: string;
  source_type: string;
  target_schema: string;
  schema_version: string;
  pages: PageRepresentation[];
  email?: EmailRepresentation | null;
  warnings?: string[];
}

export interface DocumentSummary {
  docId: string;
  parentDocId?: string | null;
  idempotencyKey: string;
  sourceType: string;
  targetSchema: string;
  schemaVersion: string;
  originalFilename?: string | null;
  sha256?: string | null;
  status: string;
  processingError?: string | null;
  errorStage?: string | null;
  receivedAt: string;
  parsedAt?: string | null;
  extractedAt?: string | null;
  autoApprovedAt?: string | null;
  humanApprovedAt?: string | null;
  dispatchedAt?: string | null;
}

export interface DocumentListResponse {
  total: number;
  page: number;
  pageSize: number;
  items: DocumentSummary[];
}

export interface DocumentEventDto {
  eventId: number;
  eventType: string;
  fromStatus?: string | null;
  toStatus?: string | null;
  detailsJson?: string | null;
  createdAt: string;
}

export interface ReviewAuditDto {
  auditId: number;
  reviewer?: string | null;
  action: string;
  fieldPath?: string | null;
  oldValueJson?: string | null;
  newValueJson?: string | null;
  evidenceJson?: string | null;
  note?: string | null;
  createdAt: string;
}

export interface OutboxMessageDto {
  id: number;
  docId: string;
  dispatchKey: string;
  status: 'PENDING' | 'SENT' | 'RETRY_WAIT' | 'DEAD_LETTER';
  retryCount: number;
  nextRetryAt: string;
  lastError?: string | null;
  createdAt: string;
  sentAt?: string | null;
}

export interface DocumentDetailResponse extends DocumentSummary {
  modelName?: string | null;
  promptVersion?: string | null;
  draftJson?: string | null;
  finalJson?: string | null;
  validationErrors?: string | null;
  events: DocumentEventDto[];
  reviewAudits: ReviewAuditDto[];
  outboxMessages?: OutboxMessageDto[];
}

export interface ReviewQueueItem {
  docId: string;
  parentDocId?: string | null;
  sourceType: string;
  targetSchema: string;
  schemaVersion: string;
  originalFilename?: string | null;
  status: string;
  modelName?: string | null;
  promptVersion?: string | null;
  blockingErrorCount: number;
  warningCount: number;
  errorSummary: string[];
  receivedAt: string;
  updatedAt: string;
}

export interface ChildDocumentLink {
  docId: string;
  originalFilename?: string | null;
  sourceType: string;
  status: string;
}

export interface ReviewDetailResponse {
  docId: string;
  parentDocId?: string | null;
  sourceType: string;
  targetSchema: string;
  schemaVersion: string;
  originalFilename?: string | null;
  status: string;
  modelName?: string | null;
  promptVersion?: string | null;
  receivedAt: string;
  representation?: DocumentRepresentation | null;
  draftExtraction?: GenericDraftExtraction | null;
  workingExtraction?: GenericDraftExtraction | null;
  normalizedPreview?: any;
  finalExtraction?: any;
  validationIssues: ValidationIssue[];
  reviewAudits: ReviewAuditDto[];
  attachments: ChildDocumentLink[];
}

export interface SaveReviewDraftResponse {
  docId: string;
  status: string;
  blockingErrorCount: number;
  warningCount: number;
  issues: ValidationIssue[];
  normalizedPreview?: any;
  savedAt: string;
}

export interface ApproveReviewResponse {
  approved: boolean;
  docId: string;
  status: string;
  blockingErrorCount: number;
  warningCount: number;
  issues: ValidationIssue[];
  finalJson?: string | null;
  auditRecordsCreated: number;
}

export interface HighlightOverlay {
  fieldPath: string;
  label: string;
  page: number;
  bbox: [number, number, number, number];
  isActive: boolean;
  hasError: boolean;
  isManual: boolean;
  quote?: string;
}

export interface MetricsOverviewResponse {
  from?: string | null;
  to?: string | null;
  targetSchema?: string | null;
  ingestionCount: number;
  parseAttemptCount: number;
  parseSuccessCount: number;
  parseSuccessRate?: number | null;
  extractionAttemptCount: number;
  extractionSuccessCount: number;
  extractionSuccessRate?: number | null;
  decidedDocumentCount: number;
  autoApprovedCount: number;
  autoApprovalCoverage?: number | null;
  humanReviewCount: number;
  humanReviewRate?: number | null;
  humanApprovedCount: number;
  pendingReviewCount: number;
  processingFailedCount: number;
  rejectedCount: number;
  dispatchPendingCount: number;
  dispatchedCount: number;
  dispatchAttemptCount: number;
  dispatchSuccessCount: number;
  dispatchDeadLetterCount: number;
  dispatchSuccessRate?: number | null;
  statusBreakdown: Record<string, number>;
}

export interface MetricsQualityResponse {
  from?: string | null;
  to?: string | null;
  targetSchema?: string | null;
  autoApprovedTotalCount: number;
  autoApprovalSampleAuditedCount: number;
  autoApprovalAuditPassCount: number;
  autoApprovalAuditFailCount: number;
  autoApprovalPrecision?: number | null;
  precisionWilsonLower95?: number | null;
  precisionWilsonUpper95?: number | null;
  minimumSampleSizeForConfidence: number;
  precisionSampleStatus: 'INSUFFICIENT_SAMPLE' | 'SUFFICIENT';
  precisionNote: string;
  exactMatchEvaluatedCount: number;
  exactMatchCount: number;
  exactMatchRate?: number | null;
  humanReviewedEvaluatedCount: number;
  humanReviewedExactMatchCount: number;
  humanReviewedExactMatchRate?: number | null;
  exactMatchPopulationNote: string;
  evidenceEvaluatedFieldCount: number;
  evidenceValidFieldCount: number;
  evidenceValidityRate?: number | null;
}

export interface FieldAccuracyMetric {
  fieldName: string;
  evaluatedCount: number;
  matchedCount: number;
  accuracyRate?: number | null;
  validationIssueCount: number;
  topErrorCodes: string[];
}

export interface MetricsFieldsResponse {
  from?: string | null;
  to?: string | null;
  targetSchema?: string | null;
  evaluatedDocumentCount: number;
  fields: FieldAccuracyMetric[];
}

export interface AutoApprovalAuditCandidate {
  docId: string;
  originalFilename?: string | null;
  targetSchema: string;
  schemaVersion: string;
  status: string;
  modelName?: string | null;
  promptVersion?: string | null;
  autoApprovedAt: string;
  isAudited: boolean;
  auditVerdict?: 'PASS' | 'FAIL' | null;
  auditedBy?: string | null;
  auditedAt?: string | null;
  auditNote?: string | null;
}

export interface AutoApprovalAuditSampleResponse {
  requestedSampleRate: number;
  totalAutoApprovedCount: number;
  targetSampleCount: number;
  auditedCount: number;
  pendingAuditCount: number;
  candidates: AutoApprovalAuditCandidate[];
}

// ---- Model Registry & Table-Driven Extraction Results Viewer ----
export interface ModelProfileDto {
  profileId: string;
  provider: string;
  baseUrl?: string | null;
  modelName: string;
  modelVersion?: string | null;
  inferenceMode: string;
  promptMode: string;
  promptVersion?: string | null;
  outputFormat?: string | null;
  useFewShot: boolean;
  canonicalSampleLimit: number;
  applicableTasks: string[];
  applicableSchemas: string[];
  status: string;
  notes?: string | null;
}

export interface ModelListResponse {
  registryVersion: string;
  profiles: ModelProfileDto[];
}

export interface ModelRunSummary {
  modelProfileId: string;
  modelName?: string | null;
  inferenceMode?: string | null;
  durationMs: number;
  promptTokens?: number | null;
  completionTokens?: number | null;
  leafNormF1?: number | null;
  blockingErrorCount: number;
  warningCount: number;
  success: boolean;
  errorCode?: string | null;
  sourceTag?: string | null;
  createdAt: string;
}

export interface ModelRunTableResult extends ModelRunSummary {
  tables: TableResultSection[];
}

export interface ExtractionResultSummary {
  docId: string;
  originalFilename?: string | null;
  sourceType: string;
  targetSchema: string;
  schemaVersion: string;
  status: string;
  ingestionSource?: 'LLM_PRIMARY' | 'GT_IMPORT' | string;
  modelName?: string | null;
  modelProfileId?: string | null;
  inferenceMode?: string | null;
  promptVersion?: string | null;
  templateGroup?: string | null;
  receivedAt: string;
  extractedAt?: string | null;
  dispatchedAt?: string | null;
  hasDraft: boolean;
  hasFinal: boolean;
  hasProjectedTables: boolean;
  projectedHeaderTable?: string | null;
  projectedHeaderPk?: string | null;
  blockingErrorCount: number;
  warningCount: number;
  headerPreview: Record<string, string | null>;
  childCounts: Record<string, number>;
  modelRuns?: ModelRunSummary[];
}

export interface ExtractionResultListResponse {
  total: number;
  page: number;
  pageSize: number;
  availableTemplateGroups?: string[];
  availableModelProfiles?: string[];
  availableSourceTags?: string[];
  items: ExtractionResultSummary[];
}

export interface TableColumnDef {
  columnName: string;
  sqlType: string;
  nullable: boolean;
  fieldKey?: string | null;
  label: string;
  description?: string | null;
  dataType: string;
  required: boolean;
  isPrimaryKey: boolean;
  isForeignKey: boolean;
  isSequence: boolean;
  isConstant: boolean;
  isMapped: boolean;
  isRawColumn: boolean;
  requiresInternalMapping?: boolean;
  internalMappingNote?: string | null;
  constantTemplate?: string | null;
  allowedValues?: string[] | null;
}

export interface TableCellEvidence {
  blockId?: string | null;
  quote?: string | null;
  page?: number | null;
  bbox?: number[] | null;
}

export interface TableCell {
  columnName: string;
  fieldKey?: string | null;
  fieldPath?: string | null;
  value?: string | null;
  normalizedValue?: string | null;
  status: 'PRESENT' | 'NOT_FOUND' | 'UNREADABLE' | 'AMBIGUOUS' | 'SYSTEM' | 'UNMAPPED';
  origin: 'MODEL' | 'MANUAL' | 'SYSTEM';
  changedFromModel: boolean;
  modelValue?: string | null;
  evidence: TableCellEvidence[];
  issues: ValidationIssue[];
}

export interface TableRow {
  rowIndex: number;
  cells: Record<string, TableCell>;
}

export interface TableResultSection {
  tableName: string;
  role: 'HEADER' | 'CHILD';
  groupKey: string;
  displayLabel: string;
  primaryKeyColumn?: string | null;
  foreignKeyColumn?: string | null;
  lineNoColumn?: string | null;
  required: boolean;
  columns: TableColumnDef[];
  modelRows: TableRow[];
  finalRows: TableRow[];
  projectedDbRows: Record<string, any>[];
}

export interface TaskExecutionBrief {
  executionId: string;
  taskId: string;
  modelProfileId?: string | null;
  modelName?: string | null;
  inferenceMode?: string | null;
  isDryRun: boolean;
  status: string;
  durationMs: number;
  promptTokens?: number | null;
  completionTokens?: number | null;
  errorCode?: string | null;
  createdAt: string;
}

export interface TableDrivenExtractionResult {
  docId: string;
  originalFilename?: string | null;
  sourceType: string;
  targetSchema: string;
  schemaVersion: string;
  schemaDisplayName: string;
  schemaDescription?: string | null;
  status: string;
  modelName?: string | null;
  modelProfileId?: string | null;
  inferenceMode?: string | null;
  promptVersion?: string | null;
  templateGroup?: string | null;
  receivedAt: string;
  extractedAt?: string | null;
  dispatchedAt?: string | null;
  hasDraft: boolean;
  hasFinal: boolean;
  hasProjectedTables: boolean;
  headerTargetTable?: string | null;
  projectedHeaderPk?: string | null;
  validationIssues: ValidationIssue[];
  tables: TableResultSection[];
  modelRuns?: ModelRunTableResult[];
  taskExecutions: TaskExecutionBrief[];
  representation?: DocumentRepresentation | null;
}

export interface DryRunTableExtractionResponse {
  docId: string;
  targetSchema: string;
  schemaVersion: string;
  success: boolean;
  modelProfileId?: string | null;
  modelName?: string | null;
  inferenceMode?: string | null;
  durationMs: number;
  promptTokens?: number | null;
  completionTokens?: number | null;
  blockingErrorCount: number;
  warningCount: number;
  errorCode?: string | null;
  errorMessage?: string | null;
  validationIssues: ValidationIssue[];
  tables: TableResultSection[];
}
