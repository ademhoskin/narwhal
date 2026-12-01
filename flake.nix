{
  description = "narwhal - reproducible container builds and deployment with Nix flakes and podman";

  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";
  };

  outputs =
    { self, nixpkgs }:
    let
      systems = [
        "x86_64-linux"
        "aarch64-linux"
        "x86_64-darwin"
        "aarch64-darwin"
      ];
      forAllSystems = f: nixpkgs.lib.genAttrs systems (system: f nixpkgs.legacyPackages.${system});
      devSystems = [
        "x86_64-linux"
        "aarch64-linux"
      ];
      forDevSystems = f: nixpkgs.lib.genAttrs devSystems (system: f nixpkgs.legacyPackages.${system});
    in
    {
      # Helpers for defining container images in a user's flake:
      #   narwhal.lib.${system}.mkImage { pkgs = ...; ... }
      lib = forAllSystems (pkgs: import ./nix/lib.nix { inherit (pkgs) lib; });

      packages = nixpkgs.lib.genAttrs [ "x86_64-linux" "aarch64-linux" ] (
        system:
        let
          pkgs = nixpkgs.legacyPackages.${system};
        in
        {
          default = pkgs.callPackage ./nix/package.nix { };
          narwhal = pkgs.callPackage ./nix/package.nix { };
        }
        // nixpkgs.lib.optionalAttrs (system == "x86_64-linux") {
          musl = pkgs.callPackage ./nix/musl.nix {
            muslCC = pkgs.pkgsCross.musl64.stdenv.cc;
          };
        }
      );

      devShells = forDevSystems (
        pkgs:
        let
          muslCC = pkgs.pkgsCross.musl64.stdenv.cc;
        in
        {
          default = pkgs.mkShell {
            name = "narwhal";
            packages = with pkgs; [
              dotnet-sdk_11
              clang
              llvm
              binutils
              zlib
              git
              jq
              oras
            ];
            env = {
              DOTNET_CLI_TELEMETRY_OPTOUT = "1";
              DOTNET_NOLOGO = "1";
              DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1";
              DOTNET_CLI_UI_LANGUAGE = "en-US";
            };
            shellHook = ''
              export NUGET_PACKAGES="$PWD/.nuget/packages"
              echo "narwhal devshell: $(dotnet --version)"
            '';
          };
        }
        // nixpkgs.lib.optionalAttrs (pkgs.stdenv.hostPlatform.system == "x86_64-linux") {
          musl = pkgs.mkShell {
            name = "narwhal-musl";
            packages = [
              pkgs.dotnet-sdk_11
              pkgs.clang
              pkgs.llvm
              pkgs.binutils
              pkgs.zlib
              pkgs.git
              pkgs.jq
              pkgs.oras
              muslCC
            ];
            env = {
              DOTNET_CLI_TELEMETRY_OPTOUT = "1";
              DOTNET_NOLOGO = "1";
              DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1";
              DOTNET_CLI_UI_LANGUAGE = "en-US";
              MUSL_GCC = "${muslCC}/bin/${muslCC.targetPrefix}gcc";
            };
            shellHook = ''
              export NUGET_PACKAGES="$PWD/.nuget/packages"
              echo "narwhal musl devshell: $(dotnet --version) ($MUSL_GCC)"
            '';
          };
        }
      );

      formatter = forAllSystems (pkgs: pkgs.nixfmt);
    };
}
