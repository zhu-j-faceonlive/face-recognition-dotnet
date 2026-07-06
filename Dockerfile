# ── Build stage ─────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY face-recognition-dotnet.csproj ./
RUN dotnet restore face-recognition-dotnet.csproj

COPY . .
RUN dotnet publish face-recognition-dotnet.csproj -c Release -o /app/publish /p:UseAppHost=false

# ── Runtime stage ───────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./

# The licensed FaceOnLive native library is NOT bundled in this image.
# Mount it at runtime and point FACEONLIVE_SDK_LIB at it, e.g.:
#   docker run -p 8080:8080 \
#     -e FACEONLIVE_LICENSE_KEY=<YOUR_LICENSE_KEY> \
#     -e FACEONLIVE_SDK_LIB=/opt/faceonlive/libfaceonlive.so \
#     -v /path/to/sdk:/opt/faceonlive \
#     face-recognition-dotnet
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "face-recognition-dotnet.dll"]
