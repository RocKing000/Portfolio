/**
 * The canonical OCR field registry, imported from the file the .NET API embeds and the processing service reads.
 * Document and field definitions are not repeated in this application.
 */
import registry from '../../../../../../shared/ocr-registry/ocr-field-registry.v1.json';

export interface RegistryField {
  name: string;
  label: string;
  sensitivity: string;
  canonicalKey: string;
  side?: string;
}

export interface RegistryDocument {
  displayName: string;
  primaryIdentifier: string;
  uncertaintyPolicy?: string;
  fullText?: boolean;
  pages?: { side: string; role: string; label: string; mandatory: boolean }[];
  fields: RegistryField[];
}

export const OCR_REGISTRY_VERSION: string = registry.registryVersion;
export const OCR_DOCUMENTS = registry.documents as unknown as Record<string, RegistryDocument>;

export function documentName(type: string | null | undefined): string {
  return type ? (OCR_DOCUMENTS[type]?.displayName ?? type) : 'Not recognised';
}

export function fieldLabel(type: string | null | undefined, name: string): string {
  return (type && OCR_DOCUMENTS[type]?.fields.find((f) => f.name === name)?.label) || name;
}

export function pageLabel(type: string | null | undefined, side: string): string {
  return (type && OCR_DOCUMENTS[type]?.pages?.find((p) => p.side === side)?.label) || (side === 'BACK' ? 'Back' : 'Front');
}
