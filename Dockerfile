# syntax=docker/dockerfile:1
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0.400
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime:10.0.11-noble
ARG NODE_IMAGE=node:24.15.0-bookworm-slim
ARG BROWSER_CACHE_IMAGE=node:24.15.0-bookworm-slim

FROM ${BROWSER_CACHE_IMAGE} AS browser-cache

FROM ${DOTNET_SDK_IMAGE} AS dotnet-build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/ src/
RUN dotnet publish src/VideoFactory.Bot/VideoFactory.Bot.csproj \
    --configuration Release --output /out --no-self-contained /p:UseAppHost=false

FROM dotnet-build AS dotnet-tests
COPY tests/ tests/
COPY contracts/ contracts/
COPY scripts/style-reference-cv-worker.py scripts/
COPY Ai_Video_Creator.slnx ./
ENTRYPOINT ["dotnet", "test", "tests/VideoFactory.Bot.Tests", "--filter", "FullyQualifiedName~RenderHostProcessAdapterTests"]

FROM ${NODE_IMAGE} AS render-source
WORKDIR /render-host
COPY render-host/package.json render-host/package-lock.json ./
RUN npm ci
# Keep the large browser download independent from changes to the templates.
RUN --mount=from=browser-cache,target=/browser-cache,ro \
    if [ -d /browser-cache/opt/video-factory/render-host/node_modules/.remotion ]; then \
      cp -a /browser-cache/opt/video-factory/render-host/node_modules/.remotion node_modules/.remotion; \
    fi \
    && timeout 900s node --input-type=module -e "import {ensureBrowser} from '@remotion/renderer'; await ensureBrowser();"
COPY render-host/src/ src/
COPY render-host/scripts/prepare-fonts.mjs scripts/prepare-fonts.mjs
COPY render-host/tsconfig.json render-host/tsconfig.build.json ./
RUN NODE_USE_ENV_PROXY=1 npm run prepare-fonts && npm run build

FROM render-source AS render-build
RUN npm prune --omit=dev

FROM ${NODE_IMAGE} AS mimic-build
WORKDIR /mimic-runtime
COPY tools/mimic-runtime/package.json tools/mimic-runtime/package-lock.json ./
RUN npm ci --omit=dev --ignore-scripts --no-audit --no-fund

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime-base
USER root
RUN apt-get update && apt-get install -y --no-install-recommends \
    ca-certificates ffmpeg python3 python3-venv \
    libasound2t64 libatk1.0-0t64 libatk-bridge2.0-0t64 libcups2t64 \
    libdrm2 libgbm1 libglib2.0-0t64 libgtk-3-0t64 libnspr4 libnss3 \
    libx11-6 libx11-xcb1 libxcb1 libxcomposite1 libxdamage1 libxext6 \
    libxfixes3 libxrandr2 libxrender1 libxshmfence1 libgomp1 fonts-liberation \
    && rm -rf /var/lib/apt/lists/*
COPY scripts/requirements-whisper.txt /opt/requirements-whisper.txt
RUN python3 -m venv /opt/venv \
    && /opt/venv/bin/pip install --no-cache-dir --timeout 30 --retries 2 -r /opt/requirements-whisper.txt
COPY --from=render-build /usr/local/bin/node /usr/local/bin/node
COPY --from=render-build --chown=1654:1654 /render-host/ /opt/video-factory/render-host/
COPY --from=mimic-build /mimic-runtime/ /opt/video-factory/mimic-runtime/
RUN install -d -o 1654 -g 1654 /workspace /models/whisper-small /home/app \
    /opt/video-factory/render-host/public/render-assets \
    && install -d -m 0700 -o 1654 -g 1654 /credentials
COPY --from=dotnet-build /out/ /opt/video-factory/
COPY scripts/whisper-worker.py scripts/style-reference-cv-worker.py scripts/container-health.py /opt/video-factory/scripts/

ENV Paths__WorkspaceRoot=/workspace \
    Storage__DataRoot=data \
    Whisper__PythonPath=/opt/venv/bin/python \
    Whisper__WorkerPath=/opt/video-factory/scripts/whisper-worker.py \
    Remotion__NodePath=/usr/local/bin/node \
    Remotion__RenderHostPath=/opt/video-factory/render-host/dist/cli.js \
    Mimic__NodePath=/usr/local/bin/node \
    Mimic__ServerEntryPath=/opt/video-factory/mimic-runtime/node_modules/mimic-reels-mcp/dist/index.js \
    WHISPER_MODEL_PATH=/models/whisper-small \
    PYTHONUNBUFFERED=1 \
    HOME=/home/app
# Remotion discovers its preinstalled browser relative to this package.json.
WORKDIR /opt/video-factory/render-host
ENV DOTNET_CONTENTROOT=/opt/video-factory
USER 1654:1654
ENTRYPOINT ["dotnet", "/opt/video-factory/VideoFactory.Bot.dll"]

# Test tooling is intentionally confined to a separate image target.
FROM runtime-base AS acceptance
COPY --from=render-source --chown=1654:1654 /render-host/node_modules/ /opt/video-factory/render-host/node_modules/
COPY --chown=1654:1654 render-host/scripts/smoke-render.ts /opt/video-factory/render-host/scripts/smoke-render.ts
COPY --chown=1654:1654 render-host/tests/ /opt/video-factory/render-host/tests/
COPY --chown=1654:1654 contracts/ /opt/video-factory/contracts/
COPY --chown=1654:1654 docs/issue-59-comparison-evidence.json /opt/video-factory/docs/issue-59-comparison-evidence.json
COPY --chown=1654:1654 tests/scripts/ /opt/video-factory/tests/scripts/
COPY --chown=1654:1654 scripts/measure-container-render.py /opt/video-factory/scripts/measure-container-render.py

FROM acceptance AS linux-tests
USER root
COPY --from=dotnet-build /usr/share/dotnet/ /usr/share/dotnet/
WORKDIR /source
COPY --chown=1654:1654 global.json Directory.Build.props Ai_Video_Creator.slnx ./
COPY --chown=1654:1654 render-host/package.json /source/package.json
COPY --chown=1654:1654 src/ src/
COPY --chown=1654:1654 tests/ tests/
COPY --chown=1654:1654 contracts/ contracts/
COPY --chown=1654:1654 scripts/whisper-worker.py scripts/style-reference-cv-worker.py scripts/container-health.py scripts/
RUN chown 1654:1654 /source \
    && ln -s /opt/video-factory/render-host /source/render-host \
    && ln -s /opt/video-factory/render-host/node_modules /source/node_modules
USER 1654:1654
RUN dotnet build Ai_Video_Creator.slnx
ENTRYPOINT ["dotnet", "test", "Ai_Video_Creator.slnx", "-m:1", "--no-build", "--no-restore"]

FROM runtime-base AS runtime
