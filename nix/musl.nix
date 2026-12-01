{
  lib,
  buildDotnetModule,
  dotnet-sdk_11,
  muslCC,
  stdenv,
}:

let
  # Keep the store copy to the sources the CLI needs, like the glibc package.
  src = lib.cleanSourceWith {
    src = ./..;
    filter =
      path: type:
      let
        base = baseNameOf (toString path);
      in
      !(builtins.elem base [
        ".git"
        ".nuget"
        ".dotnet-home"
        "artifacts"
        "out"
        "bin"
        "obj"
        "result"
      ]);
  };

  runtimeId = "linux-musl-x64";

  # NativeAOT links through CppCompilerAndLinker and passes --target=<triple>,
  # which the musl gcc driver rejects. Ship the checked-in wrapper with a store
  # bash rather than baking a /nix/store path into the source tree.
  linker = stdenv.mkDerivation {
    pname = "narwhal-musl-cc";
    version = "1";

    dontUnpack = true;

    installPhase = ''
      install -Dm755 ${./musl-cc.sh} $out/bin/musl-cc
      ln -s ${muslCC}/bin/${muslCC.targetPrefix}objcopy $out/bin/objcopy
    '';
  };
in
buildDotnetModule {
  pname = "narwhal";
  version = "0.1.0";
  inherit src;

  projectFile = "src/Narwhal/Narwhal.csproj";
  nugetDeps = ./deps.json;

  dotnet-sdk = dotnet-sdk_11;
  dotnet-runtime = null;

  # StaticExecutable gives a static-pie with no interpreter; the wrapper points
  # NativeAOT at the musl cross gcc for linking.
  selfContainedBuild = true;
  inherit runtimeId;
  dotnetFlags = [
    "-p:PublishAot=true"
    "-p:StaticExecutable=true"
    "-p:CppCompilerAndLinker=${linker}/bin/musl-cc"
  ];

  MUSL_GCC = "${muslCC}/bin/${muslCC.targetPrefix}gcc";

  nativeBuildInputs = [
    muslCC
    linker
  ];

  dontStrip = false;

  executables = [ ];

  installPhase = ''
    runHook preInstall

    mkdir -p "$out/bin"
    dotnet publish src/Narwhal/Narwhal.csproj \
      -c Release \
      -r ${runtimeId} \
      --no-restore \
      -p:PublishAot=true \
      -p:StaticExecutable=true \
      -p:CppCompilerAndLinker=${linker}/bin/musl-cc \
      -o "$out/bin"

    find "$out/bin" -maxdepth 1 -name '*.xml' -delete

    runHook postInstall
  '';

  meta = {
    description = "Reproducible containerized builds and deployment with Nix flakes and podman (static musl)";
    homepage = "https://github.com/ademhoskin/narwhal";
    license = lib.licenses.mit;
    mainProgram = "narwhal";
    platforms = [ "x86_64-linux" ];
  };
}
