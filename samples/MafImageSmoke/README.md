# MAF multimodal CodeMode smoke

This opt-in live sample calls a synthetic `read_marker_image` tool, executes `image()` in CodeMode, and verifies that the MAF provider-facing function result contains actual `DataContent` with `image/png` rather than base64 text.

```bash
bash scripts/fetch-djs.sh
export OPENAI_API_KEY="..."
export OPENAI_CHAT_MODEL_NAME="gpt-6-luna"
dotnet run --project samples/MafImageSmoke -c Release
```

The default standard OpenAI endpoint uses Responses. A custom `OPENAI_BASE_URL` uses Chat Completions and may not support multimodal function results. The image is a deterministic 16×16 solid red PNG; the expected answer is `Red.`
