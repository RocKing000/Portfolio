"""
SCORE002 — ScoringPipeline + LayerBase
Phase 1 scaffold: independent-score, FN-residual architecture.

Each layer:
  - Receives a DataFrame (full population at first layer, FN residual at subsequent)
  - Produces one or more new score/flag columns (never reads other layers' columns)
  - Returns a band decision for its own population
  - Reports its own confusion matrix + recall waterfall contribution

The pipeline accumulates all score columns into a single output DataFrame.
Band decision is a logic gate (Phase 4), not an average.
"""

from __future__ import annotations

from abc import ABC, abstractmethod
from dataclasses import dataclass, field
from typing import Optional

import numpy as np
import pandas as pd


# ---------------------------------------------------------------------------
# LayerEvalReport
# ---------------------------------------------------------------------------

@dataclass
class LayerEvalReport:
    layer_name: str
    input_n: int
    input_defaulters: int
    tp: int = 0
    fp: int = 0
    tn: int = 0
    fn: int = 0
    precision: float = 0.0
    recall: float = 0.0
    f1: float = 0.0
    f2: float = 0.0
    auc: Optional[float] = None
    incremental_defaulters_caught: int = 0   # caught by THIS layer, not by any prior layer
    cumulative_recall: float = 0.0           # filled in by pipeline after all layers run
    per_band: dict = field(default_factory=dict)

    def print(self):
        print(f"\n  [{self.layer_name}]")
        print(f"    Input: {self.input_n:,} accounts | {self.input_defaulters:,} defaulters")
        print(f"    TP={self.tp}  FP={self.fp}  FN={self.fn}  TN={self.tn}")
        print(f"    Prec={self.precision:.3f}  Rec={self.recall:.3f}  "
              f"F1={self.f1:.3f}  F2={self.f2:.3f}", end="")
        if self.auc is not None:
            print(f"  AUC={self.auc:.4f}", end="")
        print()
        print(f"    Incremental defaulters caught (new vs prior layers): {self.incremental_defaulters_caught}")
        if self.per_band:
            print(f"    Per-band:")
            for band, stats in self.per_band.items():
                print(f"      {band:<20} n={stats.get('n',0):>6}  "
                      f"def={stats.get('defaulters',0):>5}  "
                      f"prec={stats.get('precision',0):.3f}  "
                      f"rec={stats.get('recall',0):.3f}")


def _compute_metrics(labels, preds, scores=None) -> dict:
    from sklearn.metrics import precision_score, recall_score, f1_score, fbeta_score, roc_auc_score
    if preds.sum() == 0:
        return dict(tp=0, fp=0, tn=int((labels == 0).sum()), fn=int(labels.sum()),
                    precision=0.0, recall=0.0, f1=0.0, f2=0.0, auc=None)
    tp = int(np.logical_and(preds == 1, labels == 1).sum())
    fp = int(np.logical_and(preds == 1, labels == 0).sum())
    fn = int(np.logical_and(preds == 0, labels == 1).sum())
    tn = int(np.logical_and(preds == 0, labels == 0).sum())
    prec = precision_score(labels, preds, zero_division=0)
    rec  = recall_score(labels, preds, zero_division=0)
    f1   = f1_score(labels, preds, zero_division=0)
    f2   = fbeta_score(labels, preds, beta=2, zero_division=0)
    auc  = None
    if scores is not None and len(np.unique(labels)) > 1:
        try:
            auc = float(roc_auc_score(labels, scores))
        except Exception:
            pass
    return dict(tp=tp, fp=fp, tn=tn, fn=fn,
                precision=float(prec), recall=float(rec),
                f1=float(f1), f2=float(f2), auc=auc)


# ---------------------------------------------------------------------------
# LayerBase
# ---------------------------------------------------------------------------

class LayerBase(ABC):
    """Abstract base for every scoring layer in the pipeline."""

    name: str = "unnamed"

    @abstractmethod
    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        """Train this layer's detector on labeled data."""

    @abstractmethod
    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        """
        Score accounts. Returns a DataFrame with the same index as df, containing
        one or more new columns (score / flag). Must NOT read or modify any existing
        score columns from prior layers.
        """

    @abstractmethod
    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        """
        Return a risk_band Series ('High Risk' / 'Medium Risk' / 'Low Risk')
        for this layer's scored population. Index must match score_df.
        """

    def eval_report(self, score_df: pd.DataFrame, label_col: str,
                    prior_caught_mask: Optional[pd.Series] = None) -> LayerEvalReport:
        """
        Compute per-layer confusion matrix. prior_caught_mask is a boolean Series
        (True = this account was already caught as TP by a prior layer) used to
        compute incremental recall.
        """
        labels = score_df[label_col].values
        band   = self.band_decision(score_df)
        preds  = (band == "High Risk").astype(int).values

        m = _compute_metrics(labels, preds)
        report = LayerEvalReport(
            layer_name=self.name,
            input_n=len(score_df),
            input_defaulters=int(labels.sum()),
            **{k: m[k] for k in ("tp", "fp", "tn", "fn",
                                  "precision", "recall", "f1", "f2", "auc")},
        )

        # Incremental catch: TP in this layer that were FN in all prior layers
        if prior_caught_mask is not None:
            this_tp_mask = pd.Series(
                np.logical_and(preds == 1, labels == 1),
                index=score_df.index,
            )
            new_catches = this_tp_mask & ~prior_caught_mask.reindex(score_df.index, fill_value=False)
            report.incremental_defaulters_caught = int(new_catches.sum())
        else:
            report.incremental_defaulters_caught = report.tp

        # Per-band breakdown
        score_df = score_df.copy()
        score_df["_band"] = band.values
        score_df["_label"] = labels
        for bname in ("High Risk", "Medium Risk", "Low Risk"):
            sub = score_df[score_df["_band"] == bname]
            if len(sub) == 0:
                continue
            sub_labels = sub["_label"].values
            sub_preds  = (sub["_band"] == "High Risk").astype(int).values
            bm = _compute_metrics(sub_labels, sub_preds)
            report.per_band[bname] = dict(
                n=len(sub),
                defaulters=int(sub_labels.sum()),
                precision=bm["precision"],
                recall=bm["recall"],
            )

        return report


# ---------------------------------------------------------------------------
# ScoringPipeline
# ---------------------------------------------------------------------------

class ScoringPipeline:
    """
    Orchestrates multiple LayerBase instances in sequence.

    Inference mode (no label_col provided to run()):
      - All non-High-Risk accounts from Layer N pass to Layer N+1
      - Score columns accumulate; band is re-evaluated after each layer

    Evaluation mode (label_col provided):
      - FN residual from Layer N (accounts labelled positive but predicted non-High-Risk)
        is passed to Layer N+1
      - Each layer reports its own confusion matrix and incremental recall
      - Recall waterfall is printed at the end

    fast_exit_threshold:
      After the EW layer (layer 0), accounts with ew_score < threshold AND no group
      stress (group_delinquency_rate < fast_exit_group_guard) are permanently
      exited as Low Risk — they skip all remaining archetype layers.
      This reflects the business objective: SCORE002 exists to surface High and
      Medium Risk accounts; very-low-score, unstressed accounts are Low Risk by
      definition and there is no value in running expensive layers on them.
      Set to None (default) to disable and preserve original behaviour.
    """

    def __init__(self, layers: list[LayerBase], label_col: Optional[str] = None,
                 fast_exit_threshold: Optional[float] = None,
                 fast_exit_group_guard: float = 0.05):
        self.layers = layers
        self.label_col = label_col
        self.fast_exit_threshold = fast_exit_threshold
        self.fast_exit_group_guard = fast_exit_group_guard
        self.reports: list[LayerEvalReport] = []

    def run(self, df: pd.DataFrame,
            pre_screen_mask: Optional[pd.Series] = None,
            label_col: Optional[str] = None) -> pd.DataFrame:
        """
        Run the full pipeline on df.

        pre_screen_mask: boolean Series, True = safe (skip all scoring).
        label_col: if provided, enables evaluation mode (FN residual propagation + waterfall).

        Returns df augmented with all score/flag columns + 'pipeline_band' column.
        """
        label_col = label_col or self.label_col
        eval_mode = (label_col is not None) and (label_col in df.columns)

        # Apply pre-screen gate
        if pre_screen_mask is not None:
            safe_idx   = df.index[pre_screen_mask]
            score_idx  = df.index[~pre_screen_mask]
        else:
            safe_idx  = pd.Index([])
            score_idx = df.index

        result = df.copy()
        result["pipeline_band"] = "Low Risk"           # default for safe bucket
        result.loc[safe_idx, "pipeline_band"] = "Low Risk"
        result["archetype"] = ""                       # populated by layers that support it

        # Track which defaulters have already been caught (TP) by prior layers
        if eval_mode:
            total_defaulters = int(df[label_col].sum())
            caught_mask = pd.Series(False, index=df.index)
        else:
            total_defaulters = None
            caught_mask = None

        # Layer-by-layer pass
        active_idx = score_idx
        self.reports = []

        for i, layer in enumerate(self.layers):
            if len(active_idx) == 0:
                break

            active_df = result.loc[active_idx]

            # Score
            scored = layer.score(active_df)
            for col in scored.columns:
                result.loc[active_idx, col] = scored[col]

            # Band decision for active population
            layer_df  = result.loc[active_idx]
            band_ser  = layer.band_decision(layer_df)
            result.loc[active_idx, "pipeline_band"] = band_ser.values

            # Archetype tagging (optional — layers that implement archetype_mask)
            if hasattr(layer, "archetype_mask"):
                arch_mask = layer.archetype_mask(layer_df)
                arch_idx  = active_idx[arch_mask.values]
                result.loc[arch_idx, "archetype"] = layer.name.split("(")[0].strip()

            # Evaluation report
            if eval_mode:
                rpt = layer.eval_report(layer_df, label_col, prior_caught_mask=caught_mask)
                self.reports.append(rpt)
                # Update caught mask: any account predicted High Risk with true label=1
                tp_mask = pd.Series(
                    np.logical_and(band_ser.values == "High Risk",
                                   layer_df[label_col].values == 1),
                    index=active_idx,
                )
                caught_mask = caught_mask | tp_mask

            # Pass FN residual (or all non-High-Risk) to next layer
            if i < len(self.layers) - 1:
                if eval_mode:
                    # FN residual: labelled positive but not caught as High Risk
                    fn_mask = pd.Series(
                        np.logical_and(band_ser.values != "High Risk",
                                       layer_df[label_col].values == 1),
                        index=active_idx,
                    )
                    # Store FN residual column for reference
                    result[f"fn_residual_layer{i}"] = False
                    result.loc[active_idx[fn_mask.values], f"fn_residual_layer{i}"] = True
                    active_idx = active_idx[
                        (band_ser.values != "High Risk")
                    ]
                else:
                    # Inference: all non-High-Risk pass through
                    active_idx = active_idx[band_ser.values != "High Risk"]

                # Fast-exit after EW layer (layer 0): very-low-score, unstressed accounts
                # skip all remaining archetype layers and stay Low Risk.
                # Applied after residual filtering so active_idx and band_ser stay aligned.
                # Guard: group_delinquency_rate >= fast_exit_group_guard bypasses exit
                # so contagion/IF still run on any account in a deteriorating group.
                if i == 0 and self.fast_exit_threshold is not None and "ew_score" in result.columns:
                    ew_scores = result.loc[active_idx, "ew_score"].fillna(0).values
                    low_ew    = ew_scores < self.fast_exit_threshold
                    if "group_delinquency_rate" in result.columns:
                        grp_rate = result.loc[active_idx, "group_delinquency_rate"].fillna(0).values
                        stressed = grp_rate >= self.fast_exit_group_guard
                    else:
                        stressed = np.zeros(len(active_idx), dtype=bool)
                    exit_mask = low_ew & ~stressed
                    n_exited  = int(exit_mask.sum())
                    if n_exited > 0:
                        if eval_mode and label_col in result.columns:
                            exited_def = int(result.loc[active_idx[exit_mask], label_col].sum())
                            print(f"  [Fast-exit] {n_exited:,} Low Risk accounts skip archetype layers "
                                  f"(EW < {self.fast_exit_threshold}, unstressed) | "
                                  f"defaulters exited: {exited_def}")
                        else:
                            print(f"  [Fast-exit] {n_exited:,} Low Risk accounts skip archetype layers "
                                  f"(EW < {self.fast_exit_threshold}, unstressed)")
                    active_idx = active_idx[~exit_mask]

        # Print waterfall if eval mode
        if eval_mode and self.reports and total_defaulters:
            self._print_waterfall(total_defaulters)

        return result

    def _print_waterfall(self, total_defaulters: int):
        print("\n" + "=" * 70)
        print("  RECALL WATERFALL")
        print("=" * 70)
        print(f"  {'Layer':<28} {'Input':>8} {'IncrCaught':>12} {'CumRecall':>10}")
        print("-" * 70)
        cumulative = 0
        for rpt in self.reports:
            cumulative += rpt.incremental_defaulters_caught
            rpt.cumulative_recall = cumulative / total_defaulters if total_defaulters else 0.0
            print(f"  {rpt.layer_name:<28} {rpt.input_n:>8,} "
                  f"{rpt.incremental_defaulters_caught:>12,} "
                  f"{rpt.cumulative_recall:>9.1%}")
        print("-" * 70)
        print(f"  {'Total defaulters in population':<28} {total_defaulters:>8,}")
        print("=" * 70)
