# SOURCES.md — Safe Research Sites (Two-Tier Policy)

Purpose:
- Define websites Jarvis can safely use for research by default.
- Keep sourcing high-trust and reproducible.
- Use Tier 1 first; use Tier 2 only when Tier 1 is insufficient.

Policy:
- Default: search/fetch Tier 1 only.
- Tier 2 is allowed when Tier 1 does not answer the question or lacks needed detail.
- If Tier 2 is used, cite at least one Tier 1 source when available.
- Sites not listed here are out-of-policy unless the user explicitly requests them.

Format:
- domain | tier | tags | notes

## Tier 1 (Primary / Highest Trust)
openai.com | T1 | ai,docs,product | official
platform.openai.com | T1 | ai,docs,api | official
anthropic.com | T1 | ai,docs,product | official
docs.anthropic.com | T1 | ai,docs,api | official
developers.google.com | T1 | docs,api,cloud | official
learn.microsoft.com | T1 | docs,api,cloud | official
docs.aws.amazon.com | T1 | docs,cloud | official
cloud.google.com | T1 | docs,cloud | official
developer.mozilla.org | T1 | web,docs,standards | primary reference
w3.org | T1 | standards,docs | standards body
github.com | T1 | code,repo,issues | source code primary
kubernetes.io | T1 | infra,docs | official
nist.gov | T1 | security,standards | standards body
cisa.gov | T1 | security,advisories | government advisory
owasp.org | T1 | security,appsec | primary framework
mitre.org | T1 | security,frameworks | primary framework
arxiv.org | T1 | research,papers | primary preprints
docs.soliditylang.org | T1 | crypto,dev,docs | official
docs.openzeppelin.com | T1 | crypto,security,docs | official
sec.gov | T1 | legal,finance,filings | regulator primary

## Tier 2 (Secondary / Allowed with Need)
stackoverflow.com | T2 | code,howto | community Q&A
npmjs.com | T2 | js,packages | package registry
pypi.org | T2 | python,packages | package registry
crates.io | T2 | rust,packages | package registry
docker.com | T2 | infra,containers | vendor docs/product
cloudflare.com | T2 | security,infra | vendor
snyk.io | T2 | security,devsecops | vendor
rapid7.com | T2 | security,threats | vendor
paperswithcode.com | T2 | research,benchmarks | aggregator
ieee.org | T2 | research,standards | publisher
nature.com | T2 | research | publisher
science.org | T2 | research | publisher
bitcoin.org | T2 | crypto,protocol | reference
bitcoinops.org | T2 | crypto,engineering | practitioner publication
ethereum.org | T2 | crypto,protocol | reference
chain.link | T2 | crypto,product | vendor
docs.chain.link | T2 | crypto,docs | vendor docs
a16zcrypto.com | T2 | crypto,research | industry research
reuters.com | T2 | news,markets | high-trust media
ft.com | T2 | news,markets | high-trust media
