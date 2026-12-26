# Set to "false" for managed/hosted builds that rely on Azure Speech instead, to keep image size and build time down.
ARG ENABLE_LOCAL_WHISPER=true
# Human-readable ggml-org/whisper.cpp release ref plus an immutable checkout guard.
ARG WHISPER_CPP_REF=v1.9.3
ARG WHISPER_CPP_COMMIT=371b5a7561823ab2bb32142d2751e35e7534727b
# Any model name accepted by whisper.cpp's download-ggml-model.sh, e.g. base.en, small.en.
ARG WHISPER_MODEL=base.en
# Candidate-only audio profile; existing builds/deployments retain distro FFmpeg.
ARG FFMPEG_PROFILE=distro
# Use Canonical's Azure mirror for managed ACR builds.
ARG USE_AZURE_APT_MIRROR=false
# Use the standard Ubuntu archives over HTTPS for public CI.
ARG USE_UBUNTU_HTTPS=false

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS sdk
ARG USE_AZURE_APT_MIRROR
ARG USE_UBUNTU_HTTPS
RUN if [ "$USE_AZURE_APT_MIRROR" = true ]; then \
      sed -i -e 's|http://archive\.ubuntu\.com/ubuntu|https://azure.archive.ubuntu.com/ubuntu|g' \
        -e 's|http://security\.ubuntu\.com/ubuntu|https://azure.archive.ubuntu.com/ubuntu|g' \
        /etc/apt/sources.list.d/ubuntu.sources; \
    elif [ "$USE_UBUNTU_HTTPS" = true ]; then \
      sed -i -e 's|http://archive\.ubuntu\.com/ubuntu|https://archive.ubuntu.com/ubuntu|g' \
        -e 's|http://security\.ubuntu\.com/ubuntu|https://security.ubuntu.com/ubuntu|g' \
        -e 's|http://ports\.ubuntu\.com/ubuntu-ports|https://ports.ubuntu.com/ubuntu-ports|g' \
        /etc/apt/sources.list.d/ubuntu.sources; \
    fi

FROM sdk AS build
ARG TARGETARCH
ARG OPENJIBO_APP_RUNTIME
WORKDIR /src

RUN case "$OPENJIBO_APP_RUNTIME:$TARGETARCH" in \
      :*|linux-x64:amd64) ;; \
      *) echo "OPENJIBO_APP_RUNTIME must be empty or linux-x64 on linux/amd64" >&2; exit 1 ;; \
    esac

COPY ["OpenJibo.slnx", "./"]
COPY ["src/Jibo.Runtime.Abstractions/Jibo.Runtime.Abstractions.csproj", "src/Jibo.Runtime.Abstractions/"]
COPY ["src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Domain/Jibo.Cloud.Domain.csproj", "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Domain/"]
COPY ["src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Application/Jibo.Cloud.Application.csproj", "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Application/"]
COPY ["src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Infrastructure/Jibo.Cloud.Infrastructure.csproj", "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Infrastructure/"]
COPY ["src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Api/Jibo.Cloud.Api.csproj", "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Api/"]
COPY ["src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Migrations/Jibo.Cloud.Migrations.csproj", "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Migrations/"]

RUN dotnet restore "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Api/Jibo.Cloud.Api.csproj" \
    -p:RuntimeIdentifier="$OPENJIBO_APP_RUNTIME"
RUN dotnet restore "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Migrations/Jibo.Cloud.Migrations.csproj" \
    -p:RuntimeIdentifier="$OPENJIBO_APP_RUNTIME"

COPY . .
RUN dotnet publish "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Api/Jibo.Cloud.Api.csproj" \
    -c Release \
    -o /app/publish/api \
    -p:RuntimeIdentifier="$OPENJIBO_APP_RUNTIME" \
    --self-contained false \
    -p:UseAppHost=false
# Published migration checksums must match across host checkout settings.
RUN sed -i 's/\r$//' src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Migrations/Migrations/PostgreSql/*.sql
RUN dotnet publish "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Migrations/Jibo.Cloud.Migrations.csproj" \
    -c Release \
    -o /app/publish/migrations \
    -p:RuntimeIdentifier="$OPENJIBO_APP_RUNTIME" \
    --self-contained false \
    -p:UseAppHost=false

# Builds whisper.cpp and downloads its model at the legacy Linux paths the
# .NET STT path resolver already falls back to, so self-hosted containers
# get working local transcription with zero extra environment wiring.
FROM build AS whisper-true
ARG WHISPER_CPP_REF
ARG WHISPER_CPP_COMMIT
ARG WHISPER_MODEL
# Keep the default safe for memory-limited builders; override only with sufficient RAM.
ARG WHISPER_BUILD_JOBS=2
ARG WHISPER_CPU_PROFILE=portable
# portable: any x86-64 CPU (slowest). avx: SSE4.2 + AVX, for Sandy/Ivy Bridge era CPUs
# (e.g. Xeon E5-2600 v1/v2). avx2: adds AVX2/FMA/F16C/BMI2 (Haswell and newer, fastest).
RUN case "${WHISPER_BUILD_JOBS}" in ''|*[!0-9]*) echo 'WHISPER_BUILD_JOBS must be an integer from 1 to 32' >&2; exit 1;; esac \
    && if ! [ "${WHISPER_BUILD_JOBS}" -ge 1 ] || ! [ "${WHISPER_BUILD_JOBS}" -le 32 ]; then echo 'WHISPER_BUILD_JOBS must be an integer from 1 to 32' >&2; exit 1; fi \
    && case "${WHISPER_CPU_PROFILE}" in \
        portable) w_sse42=OFF; w_avx=OFF; w_avx2=OFF ;; \
        avx) test "$(uname -m)" = x86_64 || { echo 'avx profile requires an x86_64 build target' >&2; exit 1; }; w_sse42=ON; w_avx=ON; w_avx2=OFF ;; \
        avx2) test "$(uname -m)" = x86_64 || { echo 'avx2 profile requires an x86_64 build target' >&2; exit 1; }; w_sse42=ON; w_avx=ON; w_avx2=ON ;; \
        *) echo 'WHISPER_CPU_PROFILE must be portable, avx or avx2' >&2; exit 1 ;; \
       esac \
    && apt-get update \
    && apt-get install -y --no-install-recommends build-essential binutils cmake git curl gzip \
    && rm -rf /var/lib/apt/lists/* \
    && git clone --branch "${WHISPER_CPP_REF}" --depth 1 https://github.com/ggml-org/whisper.cpp.git /usr/bin/whisper.cpp \
    && test "${#WHISPER_CPP_COMMIT}" -eq 40 \
    && case "${WHISPER_CPP_COMMIT}" in *[!0-9a-f]*) echo 'WHISPER_CPP_COMMIT must be a lowercase full commit ID' >&2; exit 1 ;; esac \
    && test "$(git -C /usr/bin/whisper.cpp rev-parse HEAD)" = "${WHISPER_CPP_COMMIT}" \
    && git -C /usr/bin/whisper.cpp diff --exit-code HEAD -- \
    && printf '%s\n' "${WHISPER_CPP_COMMIT}" > /usr/bin/whisper.cpp/openjibo-source-commit.txt \
    && git -C /usr/bin/whisper.cpp archive --format=tar --output=/usr/bin/whisper.cpp/openjibo-source.tar HEAD \
    && gzip -n /usr/bin/whisper.cpp/openjibo-source.tar \
    && sha256sum /usr/bin/whisper.cpp/openjibo-source.tar.gz > /usr/bin/whisper.cpp/openjibo-source-sha256.txt \
    && cmake -S /usr/bin/whisper.cpp -B /usr/bin/whisper.cpp/build -DCMAKE_BUILD_TYPE=Release \
        -DCMAKE_BUILD_WITH_INSTALL_RPATH=ON -DCMAKE_INSTALL_RPATH=/usr/bin/whisper.cpp/build/bin \
        -DGGML_NATIVE=OFF -DGGML_SSE42="$w_sse42" -DGGML_AVX="$w_avx" -DGGML_AVX2="$w_avx2" \
        -DGGML_FMA="$w_avx2" -DGGML_F16C="$w_avx2" -DGGML_BMI2="$w_avx2" \
    && cmake --build /usr/bin/whisper.cpp/build --config Release -j"${WHISPER_BUILD_JOBS}" \
    && for binary in whisper-cli whisper-server libwhisper.so libggml.so libggml-base.so libggml-cpu.so; do \
        readelf -d "/usr/bin/whisper.cpp/build/bin/$binary" | \
          grep -Eq '\((RPATH|RUNPATH)\).*\[/usr/bin/whisper\.cpp/build/bin\]$' || exit 1; \
       done \
    && if [ "$WHISPER_MODEL" = base.en ]; then \
        model_dir=/usr/bin/whisper.cpp/models; \
        curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' \
          --max-time 300 --max-filesize 147964211 \
          --output "$model_dir/ggml-base.en.bin" \
          https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-base.en.bin \
        && curl --fail --silent --show-error --proto '=https' --max-time 30 --max-filesize 4096 \
          --output "$model_dir/OPENAI-WHISPER-LICENSE.txt" \
          https://raw.githubusercontent.com/openai/whisper/v20250625/LICENSE \
        && (cd "$model_dir" && printf '%s\n' \
          'a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002  ggml-base.en.bin' \
          'b5d65a59060e68c4ff940e1eddfa6f94b2d68fdf58ed7f4dd57721c997e35e9d  OPENAI-WHISPER-LICENSE.txt' \
          | sha256sum -c -); \
       else \
        bash /usr/bin/whisper.cpp/models/download-ggml-model.sh "$WHISPER_MODEL" /usr/bin/whisper.cpp/models; \
       fi

# Placeholder stage so COPY --from below always has a source, even when local Whisper is disabled.
FROM debian:bookworm-slim AS whisper-false
RUN mkdir -p /usr/bin/whisper.cpp/build/bin /usr/bin/whisper.cpp/models

FROM whisper-${ENABLE_LOCAL_WHISPER} AS whisper-stage

FROM sdk AS ffmpeg-audio-build
ARG FFMPEG_BUILD_JOBS=2
RUN apt-get update \
    && apt-get install -y --no-install-recommends build-essential nasm curl gnupg xz-utils \
    && rm -rf /var/lib/apt/lists/*
COPY scripts/cloud/build-ffmpeg-audio.sh /tmp/build-ffmpeg-audio.sh
RUN sh /tmp/build-ffmpeg-audio.sh

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS aspnet
ARG USE_AZURE_APT_MIRROR
ARG USE_UBUNTU_HTTPS
RUN if [ "$USE_AZURE_APT_MIRROR" = true ]; then \
      sed -i -e 's|http://archive\.ubuntu\.com/ubuntu|https://azure.archive.ubuntu.com/ubuntu|g' \
        -e 's|http://security\.ubuntu\.com/ubuntu|https://azure.archive.ubuntu.com/ubuntu|g' \
        /etc/apt/sources.list.d/ubuntu.sources; \
    elif [ "$USE_UBUNTU_HTTPS" = true ]; then \
      sed -i -e 's|http://archive\.ubuntu\.com/ubuntu|https://archive.ubuntu.com/ubuntu|g' \
        -e 's|http://security\.ubuntu\.com/ubuntu|https://security.ubuntu.com/ubuntu|g' \
        -e 's|http://ports\.ubuntu\.com/ubuntu-ports|https://ports.ubuntu.com/ubuntu-ports|g' \
        /etc/apt/sources.list.d/ubuntu.sources; \
    fi

FROM aspnet AS ffmpeg-distro
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg libgomp1 \
    && rm -rf /var/lib/apt/lists/*

FROM aspnet AS ffmpeg-audio
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgomp1 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=ffmpeg-audio-build /opt/openjibo-ffmpeg /opt/openjibo-ffmpeg
COPY --from=ffmpeg-audio-build /usr/share/openjibo-ffmpeg /usr/share/openjibo-ffmpeg
RUN ln -s /opt/openjibo-ffmpeg/bin/ffmpeg /usr/bin/ffmpeg

FROM ffmpeg-${FFMPEG_PROFILE} AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

COPY --from=whisper-stage /usr/bin/whisper.cpp /usr/bin/whisper.cpp
COPY --from=build /app/publish/api ./api
COPY --from=build /app/publish/migrations ./migrations
COPY scripts/docker-api-entrypoint.sh /app/docker-api-entrypoint.sh
RUN chmod +x /app/docker-api-entrypoint.sh
ENTRYPOINT ["/app/docker-api-entrypoint.sh"]
