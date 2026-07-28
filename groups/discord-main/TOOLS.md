# TOOLS.md — Platform Tools & Notes

This file is for *your* specifics — things unique to your setup that help the agent
use tools correctly.

## Current Runtime

This group is connected to the **local `runtime-service-openai`** stub — a plain
OpenAI chat completions proxy. It has **no tool support**: no code execution, no
file access, no web search. The model can only read and respond to text.

When a real tool-capable runtime is wired up, update this
file to list the tools it exposes.

## Notes
- Add setup-specific guidance, device nicknames, preferred behaviour, etc. below.
