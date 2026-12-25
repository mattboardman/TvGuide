#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 5 ]]; then
  echo "usage: $0 META_JSON MANIFEST_JSON MODULE_BAZEL PAKET_DEPENDENCIES ASSEMBLY_INFO [--require-version VERSION]" >&2
  exit 2
fi

meta_json="$1"
manifest_json="$2"
module_bazel="$3"
paket_dependencies="$4"
assembly_info="$5"
shift 5

required_manifest_version=""
if [[ $# -gt 0 ]]; then
  if [[ "$1" != "--require-version" || $# -ne 2 ]]; then
    echo "unknown arguments: $*" >&2
    exit 2
  fi
  required_manifest_version="$2"
fi

plugin_version="$(jq -er '.version' "$meta_json")"
target_abi="$(jq -er '.targetAbi' "$meta_json")"
plugin_guid="$(jq -er '.guid' "$meta_json")"
plugin_name="$(jq -er '.name' "$meta_json")"

version_pattern='^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$'
if [[ ! "$plugin_version" =~ $version_pattern ]]; then
  echo "meta.json version must contain four numeric components: $plugin_version" >&2
  exit 1
fi
if [[ ! "$target_abi" =~ $version_pattern ]]; then
  echo "meta.json targetAbi must contain four numeric components: $target_abi" >&2
  exit 1
fi

module_version="$(awk -F'"' '/^[[:space:]]*version[[:space:]]*=/{print $2; exit}' "$module_bazel")"
if [[ "$module_version" != "$plugin_version" ]]; then
  echo "MODULE.bazel version $module_version does not match meta.json $plugin_version" >&2
  exit 1
fi

for attribute in AssemblyVersion AssemblyFileVersion AssemblyInformationalVersion; do
  expected="[assembly: ${attribute}(\"${plugin_version}\")]"
  if ! grep -Fqx "$expected" "$assembly_info"; then
    echo "$assembly_info must contain $expected" >&2
    exit 1
  fi
done

compile_version="${target_abi%.*}"
mapfile -t jellyfin_versions < <(
  awk '$1 == "nuget" && $2 ~ /^Jellyfin\./ {print $3}' "$paket_dependencies" | sort -u
)
if [[ ${#jellyfin_versions[@]} -ne 1 || "${jellyfin_versions[0]}" != "$compile_version" ]]; then
  echo "Jellyfin package versions (${jellyfin_versions[*]:-none}) do not match target ABI $target_abi" >&2
  exit 1
fi

jq -e --arg guid "$plugin_guid" --arg name "$plugin_name" '
  type == "array" and length == 1 and
  .[0].guid == $guid and .[0].name == $name and
  (.[0].versions | type == "array") and
  ([.[0].versions[].version] | length == (unique | length)) and
  all(.[0].versions[];
    (.checksum | test("^[0-9a-fA-F]{32}$")) and
    (.changelog | type == "string") and
    (.targetAbi | test("^[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+$")) and
    (.timestamp | test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$")) and
    (.version | test("^[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+$")) and
    (. as $entry | .sourceUrl | endswith("/v" + $entry.version + "/" + $entry.targetAbi + ".-.TvGuide_" + $entry.version + ".zip")))
' "$manifest_json" >/dev/null

if [[ -n "$required_manifest_version" ]]; then
  jq -e --arg version "$required_manifest_version" --arg abi "$target_abi" '
    any(.[0].versions[]; .version == $version and .targetAbi == $abi)
  ' "$manifest_json" >/dev/null || {
    echo "manifest.json lacks a complete $required_manifest_version / $target_abi entry" >&2
    exit 1
  }
fi

mapfile -t assemblies < <(jq -er '.assemblies[]' "$meta_json" | sort -u)
required_assemblies=(Google.Protobuf.dll OpenAI.dll System.ClientModel.dll System.Memory.Data.dll TvGuide.dll)
if [[ "${assemblies[*]}" != "${required_assemblies[*]}" ]]; then
  echo "meta.json assemblies are incomplete or unexpected: ${assemblies[*]}" >&2
  exit 1
fi

echo "TvGuide release metadata is consistent: version=$plugin_version targetAbi=$target_abi"
