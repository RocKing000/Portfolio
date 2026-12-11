import {
  StationConfiguration,
  StationKey,
  WorkflowDefinition,
  WorkflowRequirement,
  WorkflowVersion,
  WorkflowVersionSummary,
} from '../../core/models/api.models';

/** Deterministic fixtures for the workflow admin specs. */
export const STATION_KEYS: StationKey[] = [
  'SESSION_INITIALIZATION',
  'DOCUMENT_CAPTURE',
  'DOCUMENT_VERIFICATION',
  'SELFIE_CAPTURE',
  'BIOMETRIC_VERIFICATION',
  'VERIFICATION_RESULT',
];

export function station(key: StationKey, sequence: number): StationConfiguration {
  return {
    stationId: `st-${sequence}`,
    key,
    sequence,
    title: key.replace('_', ' '),
    instructions: 'Follow the instructions.',
    isEnabled: true,
    captureType: key === 'DOCUMENT_CAPTURE' ? 'DOCUMENT' : key === 'SELFIE_CAPTURE' ? 'SELFIE' : 'NONE',
    requireBackSide: key === 'DOCUMENT_CAPTURE',
    ocrEnabled: key === 'DOCUMENT_VERIFICATION',
    fraudCheckEnabled: false,
    faceMatchEnabled: false,
    livenessEnabled: false,
    minConfidence: 0.75,
    livenessThreshold: 0.75,
    maxRetries: 2,
    timeoutSeconds: 300,
    failureAction: 'MANUAL_REVIEW',
    alwaysRequireManualReview: false,
    updatedAt: '2026-12-06T10:00:00Z',
  };
}

export function requirement(partial: Partial<WorkflowRequirement> = {}): WorkflowRequirement {
  return {
    key: 'AADHAAR_ID',
    name: 'Aadhaar card',
    documentType: 'AADHAAR',
    isRequired: true,
    displayOrder: 1,
    instructions: null,
    alternativeGroup: null,
    minOcrConfidence: null,
    minImageQuality: null,
    recaptureAllowed: true,
    maxAttempts: 2,
    ocrProfile: 'AADHAAR',
    requiredFields: [],
    validationPolicy: 'STANDARD',
    sides: [
      { sideKey: 'FRONT', label: 'Front', instruction: null, sequence: 1, isRequired: true },
      { sideKey: 'BACK', label: 'Back', instruction: null, sequence: 2, isRequired: true },
    ],
    ...partial,
  };
}

export function version(partial: Partial<WorkflowVersion> = {}): WorkflowVersion {
  return {
    id: 'ver-1',
    workflowDefinitionId: 'def-1',
    workflowCode: 'STANDARD_KYC',
    workflowName: 'Standard Camera KYC',
    versionNumber: 1,
    status: 'PUBLISHED',
    notes: null,
    createdAt: '2026-12-05T10:00:00Z',
    publishedAt: '2026-12-05T10:00:00Z',
    basedOnVersionId: null,
    isEditable: false,
    stations: STATION_KEYS.map((k, i) => station(k, i + 1)),
    usesRequirements: false,
    isDefault: true,
    requirements: [],
    ...partial,
  };
}

export function definition(partial: Partial<WorkflowDefinition> = {}): WorkflowDefinition {
  return {
    id: 'def-1',
    code: 'STANDARD_KYC',
    name: 'Standard Camera KYC',
    description: 'Camera-first KYC journey with six fixed stations.',
    isDefault: true,
    publishedVersion: 1,
    draftVersion: null,
    versionCount: 1,
    ...partial,
  };
}

export function summary(partial: Partial<WorkflowVersionSummary> = {}): WorkflowVersionSummary {
  return {
    id: 'ver-1',
    workflowCode: 'STANDARD_KYC',
    workflowName: 'Standard Camera KYC',
    versionNumber: 1,
    status: 'PUBLISHED',
    notes: null,
    createdAt: '2026-12-05T10:00:00Z',
    publishedAt: '2026-12-05T10:00:00Z',
    sessionCount: 3,
    ...partial,
  };
}
