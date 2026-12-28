---
name: csharp-conventions
description: Enforce project C# coding and build rules when creating, editing, or reviewing any .cs, .csproj, or Directory.Build.props file in this repository.
---

# C# Coding & Build Conventions

Follow these mandatory rules in every C# project and source file:

1. **Build properties (`Directory.Build.props`):**
   - `<Nullable>disable</Nullable>` — Do not enable nullable reference types and do not annotate reference types with `?` (value-type `Nullable<T>` like `int?` / `DateTimeOffset?` is fine).
   - `<ImplicitUsings>disable</ImplicitUsings>` — Always write explicit `using` directives at the top of every `.cs` file.
   - `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` — Keep builds strictly warning-free.

2. **Code style:**
   - **Always use braces `{ }`** on every `if`, `else`, `for`, `foreach`, `while`, `do`, `using`, and `lock` statement (even single-line bodies). Enforced as an error via `.editorconfig` (`csharp_prefer_braces = true:error`, `IDE0011`).
   - Keep code idiomatic, clean, and well-structured with explicit imports.
