FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/JaAddress.DataBuilder/JaAddress.DataBuilder.csproj \
    -c Release -o /app/publish --no-self-contained
# chiseled イメージには shell がないため、出力先ディレクトリはビルドステージで作成する
RUN mkdir /data

# shell・パッケージマネージャを含まず、非 root ユーザー（app）で実行される chiseled イメージを使用する
FROM mcr.microsoft.com/dotnet/runtime:10.0-noble-chiseled@sha256:4b36d20ce5c8478d4510d9c122decdbc449b9265784cf0c5d2f7955aefead3d0
WORKDIR /app
COPY --from=build /app/publish .
COPY --from=build --chown=$APP_UID:$APP_UID /data /data

VOLUME /data
ENTRYPOINT ["dotnet", "JaAddress.DataBuilder.dll", "--output", "/data"]
