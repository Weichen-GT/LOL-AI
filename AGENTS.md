# Coding agent instructions

Read [TODO.md](TODO.md) first. It is the shared implementation plan, acceptance checklist, current status, and scope/privacy boundary for this repository.

Build the live top-right overlay (augment pick + item recommendations) on top of the existing offline pipeline, in coherent vertical slices. Reuse .NET 10/WPF and existing tests; do not stop after proposing a plan. Prioritize augment OCR/catalog/session memory/AI integration over secondary features. Use fake providers in CI. Update TODO.md only with verified progress and include exact commands, test evidence, and blockers. Personal-use project: live recommendations are in scope (owner decision); never read game memory, inject, hook game internals or send automated input. Do not commit secrets or private screenshots. Preserve user changes; no force pushes. If multiple agents contribute, use separate branches and coordinate merges.
