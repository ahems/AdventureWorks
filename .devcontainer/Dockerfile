# Start from the base Ubuntu image
FROM mcr.microsoft.com/devcontainers/base:ubuntu-24.04

# Install prerequisites
RUN apt-get update && export DEBIAN_FRONTEND=noninteractive \
    && apt-get install -y --no-install-recommends \
        curl \
        wget \
        apt-transport-https \
        gnupg \
        ca-certificates \
        unzip \
        git-lfs \
    && git lfs install \
    && rm -rf /var/lib/apt/lists/*

# Install Node.js 24.x (Active LTS; bundles OpenSSL 3.5 with post-quantum hybrid TLS key exchange)
RUN curl -fsSL https://deb.nodesource.com/setup_24.x | bash - \
    && apt-get install -y nodejs \
    && rm -rf /var/lib/apt/lists/*

# Install Azure Static Web Apps CLI
RUN npm install -g @azure/static-web-apps-cli

