# LearnMcp.Harness

Comparison harness for Microsoft-tech Q&A quality using two agent tool setups:

1. `direct_learn_mcp`: agent gets three direct basic tools:
   - `microsoft_docs_search`
   - `microsoft_docs_fetch`
   - `microsoft_code_sample_search`
2. `javascript_orchestrator`: agent gets one `learn_mcp_javascript` tool; script orchestrates Learn MCP calls and returns only final synthesized output.

This folder is standalone by design and can be copied into a separate repository.
Run commands below assume your shell is in this folder.

## What it produces

For each question in `questions.json`, the harness records:

- model response
- latency
- provider-reported token usage (input/output/total, plus cached/reasoning when available)
- basic grounding/quality heuristics (keyword coverage, Learn link count, raw-dump detection)
- hybrid score = 30% heuristic + 70% LLM judge score (fallback to heuristic when judge output is unavailable)
- winner between the two setups

Artifacts are written to:

- `artifacts/<timestamp>/report.json`
- `artifacts/<timestamp>/report.md`

## Prerequisites

- Internet access to `https://learn.microsoft.com/api/mcp`
- One model provider:
  - OpenAI: `OPENAI_API_KEY` (+ optional `OPENAI_MODEL`, default `gpt-5.1`)
  - Azure OpenAI: `AZURE_OPENAI_ENDPOINT` (+ optional `AZURE_OPENAI_DEPLOYMENT_NAME`, default `gpt-5.1`; optional `AZURE_OPENAI_API_KEY`)

## Run with OpenAI

```bash
export OPENAI_API_KEY="<your_key>"
export OPENAI_MODEL="gpt-5.1"

dotnet run --project LearnMcp.Harness.csproj
```

## Run with Azure OpenAI

```bash
export AZURE_OPENAI_ENDPOINT="https://<resource>.cognitiveservices.azure.com"
export AZURE_OPENAI_DEPLOYMENT_NAME="gpt-5.1"
# optional if not using Azure Identity:
# export AZURE_OPENAI_API_KEY="<your_key>"

dotnet run --project LearnMcp.Harness.csproj
```

## Optional configuration

```bash
export LEARN_MCP_ENDPOINT="https://learn.microsoft.com/api/mcp"
export HARNESS_QUESTIONS_PATH="/absolute/path/to/questions.json"
export HARNESS_OUTPUT_DIR="./artifacts"
export HARNESS_MAX_QUESTIONS="50"
```
