# Which commit this image is built from, for the "Server updated" event and the Settings page (app/version.py).
# A throwaway stage, so neither git nor the history ends up in the image.
FROM python:3.13-slim AS version
RUN apt-get update \
 && apt-get install -y --no-install-recommends git \
 && rm -rf /var/lib/apt/lists/*
# CI sets this to 1, which makes git act as if someone else owned the files, to check safe.directory is in place
ARG GIT_TEST_ASSUME_DIFFERENT_OWNER=0
# Without .git (a ZIP download) the version is left unknown. "Modified" only looks at what goes into the image,
# as .dockerignore hides some tracked folders from the build.
RUN --mount=type=bind,target=/src \
    echo '{}' > /version.json; \
    if [ -d /src/.git ]; then \
      g() { git -c safe.directory=/src -c core.fileMode=false --no-optional-locks -C /src "$@"; }; \
      if commit=$(g log -1 --format=%H) && date=$(g log -1 --format=%cI) \
         && changes=$(g status --porcelain -- app pyproject.toml uv.lock .python-version Dockerfile); then \
        modified=false; [ -z "$changes" ] || modified=true; \
        printf '{"commit": "%s", "date": "%s", "modified": %s}\n' "$commit" "$date" "$modified" > /version.json; \
      fi; \
    fi

FROM python:3.13-slim

# arping: spots the PC on the network even if SSH has been switched off
RUN apt-get update \
 && apt-get install -y --no-install-recommends iputils-arping tzdata \
 && rm -rf /var/lib/apt/lists/*

COPY --from=ghcr.io/astral-sh/uv:0.11 /uv /usr/local/bin/uv

WORKDIR /srv
ENV UV_COMPILE_BYTECODE=1 UV_LINK_MODE=copy UV_PYTHON_DOWNLOADS=never

# Dependencies first (cached layer), exactly as pinned in uv.lock
COPY pyproject.toml uv.lock .python-version ./
RUN uv sync --locked --no-dev --no-install-project

COPY app ./app
COPY --from=version /version.json ./

ENV PATH="/srv/.venv/bin:$PATH" DATA_DIR=/data PYTHONUNBUFFERED=1
VOLUME /data
# 8080: the dashboard (PORT). 8443: the agent's HTTPS port (AGENT_PORT)
EXPOSE 8080 8443
HEALTHCHECK --interval=60s --timeout=5s CMD python -c "import urllib.request,os;urllib.request.urlopen(f'http://127.0.0.1:{os.environ.get(\"PORT\",\"8080\")}/api/health')"
# Both ports in one process, so there is one monitor (app/serve.py). PORT and AGENT_PORT are read by the app.
CMD ["python", "-m", "app.serve"]
