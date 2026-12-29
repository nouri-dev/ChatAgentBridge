# Patch protocol

The chatbot reply is plain text. Only these blocks are read; everything
outside them is ignored, so the chatbot may add a short summary.

## Modify an existing file

```text
<<<FILE relative/path/to/File.cs>>>
<<<SEARCH>>>
exact existing text, copied character for character
<<<REPLACE>>>
new text
<<<END>>>
```

Rules enforced by the bridge before anything is written:

- `SEARCH` must occur **exactly once** in the file. Zero or multiple
  occurrences reject the whole reply and nothing changes.
- Paths must be relative and stay inside the project (no `../`, no absolute).
- Secret-looking files (`appsettings*.json`, `.env`, `*.pem`, ...) cannot be patched.
- A replacement containing a secret-looking value is refused.
- All blocks are validated first; one bad block rejects everything.

## Create a new file

```text
<<<CREATE relative/path/to/NewFile.cs>>>
full file content
<<<END>>>
```

The target must not already exist.

## Safety

- A timestamped backup of every touched file is written to
  `.chatbridge/backups/<time>/` with a manifest.
- `chatbridge restore <project>` undoes the latest apply, including
  deleting files the patch created.
- Writes go through a temp file + move, so a crash cannot leave a
  half-written source file.
