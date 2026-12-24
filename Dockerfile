# syntax=docker/dockerfile:1
#
# Multi-stage build for the MuseLite hosted agent. The build context is the REPO ROOT (set via
# azure.yaml docker.context: .), so the sibling library projects are reachable — code-mode remote_build
# ships only the single service folder, which is why this app (server + two class libraries) needs
# container mode. Builds remotely in ACR (docker.remoteBuild) — no local Docker required.

# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore layer. The build settings (TargetFramework, CPM package versions, locked-restore mode, feeds,
# SDK pin, analyzer config) are centralized in repo-root files, so copy those first, then each project's
# .csproj + committed lock file. Restore then caches independently of source edits.
#   - UseLocalAnalyzer=false drops the private-IP analyzer ProjectReference, which lives OUTSIDE this
#     context (local builds still enforce it). It is absent from the lock files, so locked restore stays
#     valid without it.
#   - Directory.Build.targets (the nuget-audit trust gate) is intentionally NOT copied: its audit tool is
#     a local dev dependency, absent from the image, so the gate must not run here.
COPY Directory.Build.props Directory.Packages.props global.json NuGet.config SonarLint.xml ./
COPY MuseLite/MuseLite.csproj MuseLite/packages.lock.json MuseLite/
COPY MuseLite.ApprovalPolicy/MuseLite.ApprovalPolicy.csproj MuseLite.ApprovalPolicy/packages.lock.json MuseLite.ApprovalPolicy/
COPY MuseLite.DurableContext/MuseLite.DurableContext.csproj MuseLite.DurableContext/packages.lock.json MuseLite.DurableContext/
RUN dotnet restore MuseLite/MuseLite.csproj -p:UseLocalAnalyzer=false

# Build + publish: copy the three project trees and publish the server (its ProjectReferences pull in the
# two libraries). Framework-dependent publish runs on the aspnet runtime image below.
COPY MuseLite/ MuseLite/
COPY MuseLite.ApprovalPolicy/ MuseLite.ApprovalPolicy/
COPY MuseLite.DurableContext/ MuseLite.DurableContext/
RUN dotnet publish MuseLite/MuseLite.csproj -c Release -o /app --no-restore -p:UseLocalAnalyzer=false

# ---- runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./
# The hosted-agents platform probes :8088; container mode owns the port binding (replaces the code-mode
# ASPNETCORE_URLS env var). All other config comes from Azure App Configuration + the agent's env vars.
ENV ASPNETCORE_URLS=http://+:8088
EXPOSE 8088
ENTRYPOINT ["dotnet", "MuseLite.dll"]
