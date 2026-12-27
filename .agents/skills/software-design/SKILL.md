---
name: software-design
description: Applies principles from John Ousterhout's "A Philosophy of Software Design" (APOSD) to design new interfaces/modules ("Design It Twice"), audit codebases for complexity red flags, or refactor shallow layers, information leakage, and brittle error handling. Use when designing a new module/API, reviewing a PR for maintainability, or untangling complex C#/.NET code.
---

# Software Design Skill (*A Philosophy of Software Design*)

Use this skill in one of two modes depending on the user's request:
- **Design Mode** (before writing code): Apply *Design It Twice* to produce a deep, low-complexity interface.
- **Audit / Refactor Mode** (existing code or PR): Diagnose complexity symptoms, root causes, and Red Flags, then propose concrete refactors.

### Core Complexity Framework (Ch. 2–3)
Always ground recommendations in the **3 symptoms** and **2 root causes** of complexity:
- **Symptoms:**
  1. **Change Amplification** — a simple change requires edits in many files.
  2. **Cognitive Load** — a developer must hold too much context to safely make a change.
  3. **Unknown Unknowns** — it is not obvious which files or invariants must be updated when something changes.
- **Root Causes:**
  1. **Dependencies** — code cannot be understood or modified in isolation.
  2. **Obscurity** — important information is missing or not obvious from the code.
- **Strategic Mindset (Ch. 3):** Working code is not enough. Invest ~10–20% extra effort on every task in clean abstractions and small structural cleanups rather than leaving "tactical tornado" shortcuts to fix later.

---

## Mode A: Design Mode ("Design It Twice" — Ch. 11)

When designing a new module, public `*.Contracts` interface, service facade, or subsystem:

1. **Identify the Core Knowledge & Invariants:**
   - List the gnarly details that *must* be hidden (SQL locking, FIFO math, vendor protocols, retries, batching, state transitions).
   - Identify the smallest set of operations callers actually need.
2. **Draft Two Radically Different Designs (Design A vs. Design B):**
   - Do not make Design B a minor tweak of Design A. Vary the abstraction boundary, who holds state, or where complexity lives (e.g., command-oriented deep facade vs. granular entity methods; synchronous local boundary vs. async workflow).
3. **Score Both Designs Against APOSD Criteria:**
   - **Module Depth (Ch. 4):** Small, simple interface hiding substantial implementation?
   - **Information Hiding (Ch. 5):** Zero leakage of DB schema, SQL dialect, or external vendor concepts?
   - **Somewhat General-Purpose (Ch. 6):** Clean general mechanism instead of special-case branches (`if channel == "Allegro"`)? Guard against *over-generalizing* by checking: *What is the simplest interface that covers current needs? Is it easy to use for current callers?*
   - **Pull Complexity Downward (Ch. 8):** Does the implementation absorb ugly edge cases so callers stay trivial? *Guardrail:* only pull complexity downward when it is closely related to the module's core job—never turn a module into a god-class.
   - **Define Errors Out of Existence (Ch. 10):** Can common failure states become clean idempotent no-ops or explicit domain states instead of thrown exceptions, while still failing fast ("Just Crash") on unrecoverable invariant violations and surfacing distributed uncertainty explicitly?
   - **Critical-Path Performance (Ch. 20):** Simplicity and performance usually align. Keep the hot path clean and push rare special cases off the critical path; measure before micro-optimizing.
4. **Recommend & Synthesize:**
   - Choose the winning design (or hybrid) and write the exact `*.Contracts` interface signature.
   - **Description Test (Ch. 15):** If the interface contract is hard to describe concisely without listing caveats, the abstraction is likely shallow or leaky (*Red Flag: Hard to Describe*). Add interface comments only for non-obvious caller contracts (invariants, idempotency, thread safety)—never leak internal implementation details (SQL tables, locks) into `*.Contracts`.
   - Wait for approval if making architectural changes.

---

## Mode B: Code & PR Audit Mode (Red Flag Checklist)

When reviewing code, modules, or a diff, inspect for these APOSD Red Flags and cite exact files and line ranges:

### 1. Shallow Modules & Pass-Through Layers (Ch. 4 & 7)
- **Red Flag:** `Endpoint -> Service -> Manager -> Repository` chains where methods simply forward arguments with the same abstraction level (`Pass-Through Method`).
- **Red Flag:** `Pass-Through Variables` threaded manually through 4+ method signatures (use `ITenantContext` or scoped DI instead).
- **Fix:** Collapse shallow wrappers into a single deep module (e.g., Minimal API endpoint calling `IInventoryLedger` directly).

### 2. Information Leakage & Temporal Decomposition (Ch. 5)
- **Red Flag:** Two modules both depend on the same internal format, SQL column layout, status string, or external vendor DTO.
- **Red Flag:** Code split purely by execution order (`Step1Read`, `Step2Transform`, `Step3Write`) even though all steps share the same underlying data representation.
- **Fix:** Merge classes that share internal knowledge; isolate external formats strictly inside `OmniHub.Connectors.{Vendor}` or `*.Module` internals (`internal sealed`).

### 3. Overexposure & Pushed-Up Complexity (Ch. 8)
- **Red Flag:** Callers must remember to sort keys, manage retry loops, check rate limits, or pass obscure configuration knobs to use a module safely.
- **Fix:** Pull lock ordering, debouncing, sensible defaults, and retry safety downward inside the module (only when closely related to its core responsibility—avoid god-modules).

### 4. Together vs. Apart (Ch. 9)
- **Red Flag:** `Conjoined Methods`—two methods that cannot be understood independently and force constant jumping back and forth.
- **Red Flag:** General-purpose logic mixed with one-off special-case tenant/channel hacks in the same method.
- **Fix:** Combine tightly coupled fragments; separate clean general mechanisms from channel/tenant specifics.

### 5. Exception Explosion & Error Handling (Ch. 10)
- **Red Flag:** Throwing exceptions for normal operational edge cases (releasing an already-released reservation, double-scanning a barcode, ending an already-ended listing).
- **Red Flag:** Catching and rethrowing exceptions with no added context across layers.
- **Fix:** Prefer the 4 APOSD techniques in order: (1) **Define errors out of existence** via idempotent semantics, (2) **Mask** recoverable errors inside deep modules, (3) **Aggregate** handling at a single top-level boundary, or (4) **Just Crash / Fail Fast** for unrecoverable bugs or broken startup invariants.
- **DDIA Guardrail:** Never hide *distributed partial failure* (e.g., courier HTTP timeouts). Surface network uncertainty explicitly via discriminated unions (`LabelCreationOutcome.UncertainTimeout`), while still hiding vendor syntax.

### 6. Naming & Obviousness (Ch. 14 & 18)
- **Red Flag — Vague Name:** Generic identifiers (`data`, `result`, `info`, `manager`, `helper`, `process`, unqualified `status`) that fail to create a clear mental image of what the symbol is and is *not*.
- **Red Flag — Hard to Pick Name:** Struggling to name a class or method usually signals a muddled abstraction doing two unrelated things.
- **Red Flag — Nonobvious Code:** Code that cannot be understood on a quick reading—implicit/event-driven control flow where it is unclear what runs next, generic containers (`Tuple<string, int>`, `Dictionary<string, object>`) instead of named domain records, or surprising side effects that violate reader expectations.
- **Fix:** Use precise, domain-specific names and explicit types so control flow and data shapes are immediately clear.

### 7. Modifying Existing Code & Consistency (Ch. 3, 16–17)
- **Red Flag:** "Tactical tornado" patches that bolt conditionals onto broken abstractions instead of fixing the boundary.
- **Red Flag:** Introducing a new convention, naming pattern, or error style inconsistently alongside an existing one.
- **Fix:** When modifying existing code, ask *"How would I have designed this from scratch with this new requirement?"* and make the smallest clean structural improvement toward that ideal. Follow existing codebase conventions unless the new approach is dramatically better *and* you migrate all occurrences.

### 8. Comments — Only Explain *Why* (Ch. 12–13, 15)
- **Rule:** Add comments **only when the code cannot explain WHY** (non-obvious invariants, lock ordering, protocol quirks, or subtle edge-case rationale). If the code is unclear, improve the code and names first rather than commenting around it.
- **Red Flag:** Comments that echo the code (`// Increment version`) or restate method signatures.
- **Red Flag — Implementation Documentation Contaminates Interface:** Interface comments on `*.Contracts` must describe only caller-visible contracts/invariants (e.g., idempotency, thread safety), never internal storage details (SQL table names, internal locks).
- **Implementation Comment Example (`*.Module`):** `// Lock inventory_balances in (warehouse_id, sku_id) ASC order to prevent deadlocks under concurrent reservations.`

### 9. Critical-Path Performance (Ch. 20)
- **Red Flag:** Premature micro-optimizations that add complexity without profiling, or conversely, heavy allocations/round-trips/special-case checks sitting directly on the hot path.
- **Fix:** Design cleanly around the critical path, push rare special cases off it, and measure before adding optimization complexity.

---

## Required Output Format

Present findings in this concise structure:

1. **Verdict & Complexity Summary** (1–2 sentences identifying the dominant symptom—change amplification, cognitive load, or unknown unknowns—and root cause: dependencies or obscurity).
2. **Findings Table** (in Audit Mode) or **Design A vs. Design B Comparison Table** (in Design Mode):
   - Columns for Audit Mode: `Severity (Red Flag / Suggestion)` | `APOSD Principle` | `Location` | `Issue` | `Concrete Refactor`.
3. **Proposed Target Interface / Refactor Plan** (concrete C# signatures or step-by-step edits).
4. If applying refactors directly, run `dotnet build` and `dotnet test` (including `OmniHub.ArchTests`) before finishing.
