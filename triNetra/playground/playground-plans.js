// src/playground/lib/playground-plans.js
//
// Single source of truth for what appears on the /playground/home access grid.
// Separate from PLAYGROUND_MODE_IDS (playground-constants.js), which governs
// playground-mcp's tool-schema enum. hasAccess(plan.id) from
// usePlaygroundEntitlements works for any mode string here.
//
// Explorer and Stock Watchlist support self-serve PayU subscriptions. All
// other plans are admin-granted (access requested manually after engagement).
//
// labelProfessional / labelCasual: display name per mode switch state.
// preview: shown when the user toggles "Preview" on the plan card.
// 019_playground_entitlement_expiry.sql applies a 30-day expiry to 'stock_watchlist'
// grants as a fallback; Explorer grants are permanent.

export const PLAYGROUND_PLANS = [
  {
    id: 'explorer',
    label: 'Explorer',
    labelProfessional: 'Explorer',
    labelCasual: 'Explorer',
    purpose: 'Business Research.',
    preview:
      'Explorer is the full structural research mode. It applies triNetra to any business, sector, or question you bring, and produces artifacts you can save, share, and build on. Subscribe to a weekly or monthly plan to get started.',
    route: '/playground/explorer',
  },
  {
    id: 'research',
    label: 'Research',
    labelProfessional: 'Research',
    labelCasual: 'Research',
    purpose: 'Structured academic research: question to evidence to citable artifact.',
    preview:
      'Research guides you from a specific research question through literature acquisition, evidence extraction, claim validation, and synthesis. Every claim carries a source. Every contested finding is disclosed. The output is a structured research artifact you can save, build on, and self-report submission status for. Access is admin-granted.',
    route: '/playground/research',
  },
  {
    id: 'research_pipeline',
    label: 'Research Pipeline (bundle)',
    labelProfessional: 'Research Pipeline',
    labelCasual: 'Research Pipeline',
    purpose: 'Full five-phase research pipeline: scoping through synthesis.',
    preview:
      'Research Pipeline grants access to all five pipeline phases in one entitlement: Research Scoping, Literature Survey, Evidence Extraction, Claim Validation, and Research Synthesis. Each phase produces a gated artifact; once approved, a phase is permanently locked and the pipeline advances. The 30-day iteration window starts on first use.',
    route: null,
  },
  {
    id: 'research_question',
    label: 'Pipeline: Research Scoping',
    labelProfessional: 'Research Scoping',
    labelCasual: 'Research Scoping',
    purpose: 'Pipeline phase 1: define the research question and scope.',
    preview: 'Individual access to the Research Scoping phase of the research pipeline.',
    route: null,
  },
  {
    id: 'literature_survey',
    label: 'Pipeline: Literature Survey',
    labelProfessional: 'Literature Survey',
    labelCasual: 'Literature Survey',
    purpose: 'Pipeline phase 2: map the existing literature landscape.',
    preview: 'Individual access to the Literature Survey phase of the research pipeline.',
    route: null,
  },
  {
    id: 'evidence_extraction',
    label: 'Pipeline: Evidence Extraction',
    labelProfessional: 'Evidence Extraction',
    labelCasual: 'Evidence Extraction',
    purpose: 'Pipeline phase 3: extract and classify evidence from sources.',
    preview: 'Individual access to the Evidence Extraction phase of the research pipeline.',
    route: null,
  },
  {
    id: 'claim_validation',
    label: 'Pipeline: Claim Validation',
    labelProfessional: 'Claim Validation',
    labelCasual: 'Claim Validation',
    purpose: 'Pipeline phase 4: validate claims as supported, contested, or unsupported.',
    preview: 'Individual access to the Claim Validation phase of the research pipeline.',
    route: null,
  },
  {
    id: 'synthesis',
    label: 'Pipeline: Research Synthesis',
    labelProfessional: 'Research Synthesis',
    labelCasual: 'Research Synthesis',
    purpose: 'Pipeline phase 5: synthesise findings into a citable output.',
    preview: 'Individual access to the Research Synthesis phase of the research pipeline.',
    route: null,
  },
  // Data Analysis Pipeline
  {
    id: 'analysis',
    label: 'Analysis',
    labelProfessional: 'Analysis',
    labelCasual: 'Analysis',
    purpose: 'Open-ended data analysis: bring a business question and work through it to a structured decision brief.',
    preview:
      'Analysis runs inside your own AI client, not in this browser tab. Connect once, then bring any business question backed by data. It works through question framing, data assessment, pattern identification, and insight extraction with you, and saves a structured decision brief back here automatically. Access is admin-granted.',
    route: '/playground/analysis',
  },
  {
    id: 'da_data_ingestion',
    label: 'Pipeline: Data Ingestion',
    labelProfessional: 'Data Ingestion',
    labelCasual: 'Data Ingestion',
    purpose: 'Pipeline Phase 0 (optional): identify, assess, and document all data sources before profiling begins.',
    preview: 'Individual access to the Data Ingestion pre-phase of the data analysis pipeline. Run this when data is not yet in a queryable form. Produces a data inventory artifact that feeds directly into Data Profiling.',
    route: null,
  },
  {
    id: 'data_analysis_pipeline',
    label: 'Data Analysis Pipeline (bundle)',
    labelProfessional: 'Data Analysis Pipeline',
    labelCasual: 'Data Analysis Pipeline',
    purpose: 'Full five-phase data analysis pipeline: question framing through decision synthesis.',
    preview:
      'Data Analysis Pipeline grants access to all five phases in one entitlement: Question Framing, Data Profiling, Exploratory Analysis, Insight Extraction, and Decision Synthesis. Each phase produces a gated artifact; once approved, a phase is permanently locked and the pipeline advances. The 30-day iteration window starts on first use. Works across nine verticals: Financial, Marketing, Product, Sales, Customer, Operations, HR, Risk, and ESG.',
    route: null,
  },
  {
    id: 'da_question_framing',
    label: 'Pipeline: Question Framing',
    labelProfessional: 'Question Framing',
    labelCasual: 'Question Framing',
    purpose: 'Pipeline phase 1: convert a vague business problem into a precise analytical brief.',
    preview: 'Individual access to the Question Framing phase of the data analysis pipeline.',
    route: null,
  },
  {
    id: 'da_data_profiling',
    label: 'Pipeline: Data Profiling',
    labelProfessional: 'Data Profiling',
    labelCasual: 'Data Profiling',
    purpose: 'Pipeline phase 2: audit available data against the analytical brief.',
    preview: 'Individual access to the Data Profiling phase of the data analysis pipeline.',
    route: null,
  },
  {
    id: 'da_exploratory',
    label: 'Pipeline: Exploratory Analysis',
    labelProfessional: 'Exploratory Analysis',
    labelCasual: 'Exploratory Analysis',
    purpose: 'Pipeline phase 3: surface distributions, correlations, and patterns in the data.',
    preview: 'Individual access to the Exploratory Analysis phase of the data analysis pipeline.',
    route: null,
  },
  {
    id: 'da_insight_extraction',
    label: 'Pipeline: Insight Extraction',
    labelProfessional: 'Insight Extraction',
    labelCasual: 'Insight Extraction',
    purpose: 'Pipeline phase 4: extract specific, defensible findings from the pattern map.',
    preview: 'Individual access to the Insight Extraction phase of the data analysis pipeline.',
    route: null,
  },
  {
    id: 'da_decision_synthesis',
    label: 'Pipeline: Decision Synthesis',
    labelProfessional: 'Decision Synthesis',
    labelCasual: 'Decision Synthesis',
    purpose: 'Pipeline phase 5: convert findings into structured, actionable recommendations.',
    preview: 'Individual access to the Decision Synthesis phase of the data analysis pipeline.',
    route: null,
  },
  {
    id: 'da_predictive_modeling',
    label: 'Pipeline: Predictive Modeling',
    labelProfessional: 'Predictive Modeling',
    labelCasual: 'Predictive Modeling',
    purpose: 'Pipeline Phase 6 (conditional): design the predictive model layer for analyses declared as predictive in Phase 1.',
    preview: 'Individual access to the Predictive Modeling post-phase of the data analysis pipeline. Applies only when Phase 1 declared a predictive analytical method type. Guides target variable selection, feature design, model type selection, evaluation criteria, and converts model output back into the Decision Brief format.',
    route: null,
  },
  // Evaluation Pipeline
  {
    id: 'testing',
    label: 'Testing',
    labelProfessional: 'Testing',
    labelCasual: 'Testing',
    purpose: 'Structural stress testing: go/no-go before a consequential decision.',
    preview:
      'Testing applies PaaF to any structure you bring (a system, a process, a model, an argument, or a capital decision) to identify structural failure conditions, generate adversarial scenarios, and produce a go/no-go artifact. Open-ended and personal, not a deliverable with an external audience. Access is admin-granted.',
    route: '/playground/testing',
  },
  {
    id: 'evaluation_pipeline',
    label: 'Evaluation Pipeline (bundle)',
    labelProfessional: 'Evaluation Pipeline',
    labelCasual: 'Evaluation Pipeline',
    purpose: 'Full five-phase evaluation pipeline: subject definition through verdict synthesis.',
    preview:
      'Evaluation Pipeline grants access to all five phases in one entitlement: Subject Definition, Criteria Formation, Stress Generation, Execution, and Verdict Synthesis. Each phase produces a gated artifact; once approved, a phase is permanently locked and the pipeline advances. The 30-day iteration window starts on first use.',
    route: null,
  },
  {
    id: 'ev_subject_definition',
    label: 'Pipeline: Subject Definition',
    labelProfessional: 'Subject Definition',
    labelCasual: 'Subject Definition',
    purpose: 'Pipeline phase 1: define the structure being tested and the claim it must survive.',
    preview: 'Individual access to the Subject Definition phase of the evaluation pipeline.',
    route: null,
  },
  {
    id: 'ev_criteria_formation',
    label: 'Pipeline: Criteria Formation',
    labelProfessional: 'Criteria Formation',
    labelCasual: 'Criteria Formation',
    purpose: 'Pipeline phase 2: form specific, severity-tiered evaluation criteria.',
    preview: 'Individual access to the Criteria Formation phase of the evaluation pipeline.',
    route: null,
  },
  {
    id: 'ev_stress_generation',
    label: 'Pipeline: Stress Generation',
    labelProfessional: 'Stress Generation',
    labelCasual: 'Stress Generation',
    purpose: 'Pipeline phase 3: generate adversarial scenarios against each criterion.',
    preview: 'Individual access to the Stress Generation phase of the evaluation pipeline.',
    route: null,
  },
  {
    id: 'ev_execution',
    label: 'Pipeline: Execution',
    labelProfessional: 'Execution',
    labelCasual: 'Execution',
    purpose: 'Pipeline phase 4: run scenarios, record structural responses, classify outcomes.',
    preview: 'Individual access to the Execution phase of the evaluation pipeline.',
    route: null,
  },
  {
    id: 'ev_verdict_synthesis',
    label: 'Pipeline: Verdict Synthesis',
    labelProfessional: 'Verdict Synthesis',
    labelCasual: 'Verdict Synthesis',
    purpose: 'Pipeline phase 5: synthesise execution outcomes into a structured go/no-go verdict.',
    preview: 'Individual access to the Verdict Synthesis phase of the evaluation pipeline.',
    route: null,
  },
  {
    id: 'stock_watchlist',
    label: 'Stock Watchlist',
    labelProfessional: 'Stock Watchlist',
    labelCasual: 'Stock Watchhog',
    purpose: 'Weekly retrieval of NSE-listed stocks filtered against your own defined criteria.',
    preview:
      'Stock Watchlist is an application-specific demonstration of the Explorer plan. Each week, it connects to NSE data and returns every stock that clears the filters you set: PE ratio, ROE, debt-to-equity, and other fundamentals you configure. The output is a raw filtered list based entirely on your own criteria. No ranking, no advisory, no recommendation of any kind.',
    route: '/playground/stock-watchlist',
  },
];
