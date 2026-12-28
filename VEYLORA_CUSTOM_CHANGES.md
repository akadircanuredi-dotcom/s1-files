# Veylora Custom Changes (OpenMU)

This repository keeps custom Veylora MU additions modular and clearly marked so upstream `OpenMU` updates can be merged cleanly.

- **Standalone modules & partials:** `src/*/VeyloraGuard/`, `*.Veylora.cs` partial classes, and Veylora wiring plugins in `src/Startup/`.
- **Modified stock files:** Every edit in stock `src/` files is wrapped in `// [VEYLORA-CUSTOM START: ...] / // [VEYLORA-CUSTOM END]`.
- **Security note:** No signing secrets are stored in this repository. All keys and accepted client digests are loaded from environment variables or server-side key files at runtime.
