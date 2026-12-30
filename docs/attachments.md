# Reading attachments

There are three tools, for three jobs, plus an optional fourth:

| Tool | Returns | Best for |
| --- | --- | --- |
| `view_attachment` | an **image** or **small text file** inline (else a summary) | viewing a photo/image; a quick CSV/JSON/text |
| `get_attachment_text` | the **extracted text** (PDF/DOCX) inline | "what does this document say" — works over a remote connection, no filesystem |
| `get_attachment_page_image` | a **rendered page** as an inline JPEG | layout that text loses (tables, forms, signatures) or scanned/image-only PDFs |
| `create_attachment_download` (off by default) | a one-time link to the **original file** | an agent with a shell that needs the file itself |

All of them take the email (`id` or `messageId`) plus `partIndex` from the `get_email` response.

## `view_attachment` — inline image / text

`view_attachment` decodes a single attachment **in memory** and returns its content inline — nothing is written to disk:

- **Image attachments** come back as an `ImageContentBlock` so Claude vision can describe / OCR them in one round trip. Images pass through verbatim only when they're a format Claude vision accepts natively (JPEG/PNG/GIF/WebP) **and** under 1 MB; anything else (TIFF/BMP scans, oversized photos) is normalised through the same `ImageRenderer` path the OCR pass uses — white-flattened, long edge capped at 1536px, re-encoded JPEG q85 — because a raw 15 MB photo base64s past client message limits and a TIFF/SVG image block is rejected as an unsupported format. Formats that can't be decoded at all (HEIC, SVG) fall back to a summary.
- **Small text-ish files** (`text/*`, `application/json`, `application/xml`, etc., under `Mcp:AttachmentInlineTextMaxBytes` — default 256 KB) have their decoded UTF-8 text included as a text block. The displayed text is capped at the same 50,000-char window `get_attachment_text` uses (with a notice giving the total); page the rest via `get_attachment_text` `maxChars`/`offset`.
- **Any other binary type** (PDF, DOCX, zip, …) returns just a short summary pointing at the right tool: `get_attachment_text` for the document's extracted text, or `get_attachment_page_image` to view a PDF page.

The tool returns summaries for other binary types; it does not write viewed attachments to disk.

**Need the actual file on disk?** An agent with a shell can use [`create_attachment_download`](#create_attachment_download--the-original-file) where it is enabled. Otherwise, open the message in your mail client (the `webmailLink` on each result goes straight to it). `mailvec extract-attachments`, despite the name, re-runs text extraction into the database; it writes no files.

## `get_attachment_text` — the document's text

`get_attachment_text` returns the text Mailvec already extracted from the attachment at ingest time (PDF via PdfPig, DOCX via OpenXml), straight from the database — **no filesystem touched**. Because it returns a plain text block, it renders on every client and works identically over a remote (HTTP/OAuth) connection, where a returned filesystem path would be meaningless. This is the path for "summarise this contract" / "what's the total on this invoice". When extraction couldn't produce text (scanned/image-only PDF, encrypted, oversize, unsupported), it says so and points you at `get_attachment_page_image`.

Long documents are **windowed**: at most `maxChars` characters (default 50,000, capped at 200,000) starting at `offset` come back per call, and a truncated response states the total length and the next offset — extraction can store up to 2,000,000 chars per document, far past what one tool result should carry. `get_email`'s per-attachment `extractedTextChars` gives the total up front so a client can plan the paging.

## `get_attachment_page_image` — a rendered page

`get_attachment_page_image` rasterises **one page** of a PDF to a JPEG and returns it inline as an `ImageContentBlock` (the one binary type that renders reliably on every client, including a remote connector). Use it when layout carries meaning that flattened text loses — tables, forms, charts, signatures — or for **scanned / image-only PDFs** that have no text layer at all. One page per call (`page`, 1-based): read `get_attachment_text` first to find the page you need, then render just that one. The renderer caps the long edge at ~1536px (matching what Claude downsamples to anyway), so payloads stay small. Only PDFs are supported.

## `create_attachment_download` — the original file

For an agent that has a shell, such as Claude Code. The tool returns a grant, not the file: a URL, a token, the file's SHA-256, and a fixed `bash` script that fetches it with `curl`, checks the hash and saves it. The bytes never pass through the model. A grant works once, for five minutes. Any file type works, up to `Mcp:Download:MaxBytes` (25 MB). A transfer is cut off after 120 seconds, so a 25 MB file needs a connection of about 210 KB/s or better.

It is off by default, and absent when off. To enable it, read [the security notes](security.md#attachment-downloads), then:

- **Behind Cloudflare:** follow [Attachment downloads](remote-access-cloudflare.md#attachment-downloads).
- **Docker on a Mac, local clients only:** set `MCP_DOWNLOAD_ENABLED=true` and `MCP_DOWNLOAD_PUBLIC_ORIGIN=http://127.0.0.1:3333`, then run `docker compose up -d mcp`. The client must connect over HTTP; the tool is not offered over `--stdio`, which has no listener to fetch from.

What you get is the attachment as decoded from Mailvec's stored copy of the message. Binary files are sent as base64, so that is the sender's file exactly. A text file sent unencoded may have different line endings from the original. Attached emails (`message/rfc822`) are refused, because Mailvec cannot reproduce them byte for byte; an `.eml` sent as an ordinary file works.

## Attachment content indexing

Beyond delivery, attachment **contents** are indexed. At ingest time the indexer extracts text from PDF (PdfPig), DOCX / XLSX / PPTX (OpenXml), iCalendar (`.ics`) and vCard (`.vcf`), and plain text, feeding it into FTS5 and the vector index — so a query that only appears inside an attachment returns the parent email and identifies which attachment drove the hit (`matchedAttachment { partIndex, fileName }`).

Search can also **filter by attachments**: `search_emails` takes `hasAttachments` (true/false) and `attachmentType` (the token `image` — any `image/*` MIME or common image filename extension — or a filename extension like `pdf` / `docx`, matched against the filename suffix *or* the extension's known MIME, so mislabeled `application/octet-stream` attachments still match). Both work with or without a query, so "what PDFs did I get last month" is a plain filtered browse. (`unread` filters on read state the same way; see `search_emails`' description.)

Scanned / image-only PDFs (and inline/attached images) have no text layer, so the indexer leaves them at `extraction_status='no_text'` (PDFs) or `'unsupported'` (images). The **embedder** then recovers them out of band with a local Ollama vision model (`Embedder:OcrEnabled` / `ImageOcrEnabled`, both on by default; `Ollama:VisionModel`, default `qwen2.5vl:7b`): it renders each page/image, transcribes it, writes the text back as `status='ocr'`, and re-queues the message so the recovered text becomes keyword- and vector-searchable like any other. See [`docs/contributing/attachment-ocr.md`](contributing/attachment-ocr.md) and the full format/gate list in [`docs/contributing/attachment-indexing.md`](contributing/attachment-indexing.md). `get_attachment_page_image` still renders any PDF page on demand for layout Claude wants to see directly.
