"""Cross-document field consistency (D8 layer CROSS_DOCUMENT). See compare.py for the rules."""
from modules.cross_document.compare import (
    CrossDocumentResult,
    DocumentInput,
    FieldComparison,
    FieldInput,
    compare_documents,
)

__all__ = ["CrossDocumentResult", "DocumentInput", "FieldComparison", "FieldInput", "compare_documents"]
