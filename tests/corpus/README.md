# Test archive corpus

Archives used by round-trip and interop tests. Rules:

- Only archives we generate ourselves, or that a tool such as 7-Zip or Windows' built-in ZIP support creates in CI. Nothing downloaded from unknown sources.
- Keep each file under 1 MB; large-file and ZIP64 cases are generated at test time.
- Name files after what they test, e.g. `aes256-ae2-store.zip`, `zip64-many-entries.zip`, `slip-traversal.zip`.
