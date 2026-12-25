load("@aspect_rules_esbuild//esbuild:defs.bzl", "esbuild")
load("@aspect_rules_ts//ts:defs.bzl", "ts_project")
load("@aspect_rules_ts//ts:proto.bzl", "ts_proto_library")
load("@protobuf//bazel:proto_library.bzl", "proto_library")
load("@rules_dotnet//dotnet:defs.bzl", "csharp_library", "csharp_nunit_test")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load(":standalone.bzl", "link_standalone_dependencies")

package(default_visibility = ["//visibility:public"])

link_standalone_dependencies()

proto_library(
    name = "channel_numbering_proto",
    srcs = ["channel_numbering.proto"],
)

genrule(
    name = "channel_numbering_cs",
    srcs = ["channel_numbering.proto"],
    outs = ["ChannelNumbering.cs"],
    cmd = "$(location @protobuf//:protoc) --csharp_out=$(@D) -I$$(dirname $<) $<",
    tools = ["@protobuf//:protoc"],
)

ts_proto_library(
    name = "channel_numbering_ts",
    copy_files = False,
    node_modules = "//:node_modules",
    proto = ":channel_numbering_proto",
    protoc_gen_options = {"import_extension": "js"},
)

ts_project(
    name = "numbering_types",
    srcs = ["Configuration/numbering.ts"],
    no_emit = True,
    tsconfig = {"compilerOptions": {
        "module": "ESNext",
        "moduleResolution": "Bundler",
        "strict": True,
        "target": "ES2020",
        "types": [],
    }},
    deps = [":channel_numbering_ts", "//:node_modules/@bufbuild/protobuf"],
)

esbuild(
    name = "numbering_editor",
    srcs = ["package.json"],
    config = "Configuration/esbuild.ts",
    entry_point = "Configuration/numbering.ts",
    format = "iife",
    minify = True,
    output = "numbering.js",
    sourcemap = False,
    target = "es2020",
    deps = [":numbering_types", ":channel_numbering_ts", "//:node_modules/@bufbuild/protobuf"],
)

# Jellyfin loads the settings page as one embedded HTML resource.
genrule(
    name = "configuration_page",
    srcs = ["Configuration/config.template.html", ":numbering_editor"],
    outs = ["Configuration/config.html"],
    cmd = "sed '/@numbering-editor/r $(location :numbering_editor)' $(location Configuration/config.template.html) > $@",
)

csharp_library(
    name = "TvGuide",
    srcs = glob(["src/**/*.cs"]) + [":channel_numbering_cs"],
    resources = [":configuration_page"],
    target_frameworks = ["net10.0"],
    nullable = "enable",
    treat_warnings_as_errors = True,
    project_sdk = "web",
    internals_visible_to = ["TvGuide_test"],
    deps = [
        "@paket.tvguide_deps//google.protobuf",
        "@paket.tvguide_deps//jellyfin.controller",
        "@paket.tvguide_deps//jellyfin.model",
        "@paket.tvguide_deps//jellyfin.common",
        "@paket.tvguide_deps//jellyfin.data",
        "@paket.tvguide_deps//jellyfin.database.implementations",
        "@paket.tvguide_deps//microsoft.extensions.dependencyinjection.abstractions",
        "@paket.tvguide_deps//microsoft.extensions.logging.abstractions",
        "@paket.tvguide_deps//openai",
        "@paket.tvguide_deps//system.clientmodel",
        "@paket.tvguide_deps//system.memory.data",
    ],
)

csharp_nunit_test(
    name = "TvGuide_test",
    srcs = glob(["test/**/*.cs"]),
    data = [
        ":runtime_deps",
        "meta.json",
    ],
    target_frameworks = ["net10.0"],
    nullable = "enable",
    treat_warnings_as_errors = True,
    project_sdk = "web",
    deps = [
        ":TvGuide",
        "@paket.tvguide_deps//google.protobuf",
        "@paket.tvguide_deps//jellyfin.common",
        "@paket.tvguide_deps//jellyfin.controller",
        "@paket.tvguide_deps//jellyfin.data",
        "@paket.tvguide_deps//jellyfin.model",
        "@paket.tvguide_deps//microsoft.extensions.logging.abstractions",
    ],
)

filegroup(
    name = "plugin_meta",
    srcs = ["meta.json", "static/tvguide-logo.png", "static/tvguide-home-tile.png"] + glob(["static/genres/*.png"]),
)

sh_test(
    name = "release_metadata_test",
    srcs = ["scripts/verify-release-metadata.sh"],
    args = [
        "$(location meta.json)",
        "$(location manifest.json)",
        "$(location MODULE.bazel)",
        "$(location paket.dependencies)",
        "$(location src/AssemblyInfo.cs)",
    ],
    data = [
        "MODULE.bazel",
        "manifest.json",
        "meta.json",
        "paket.dependencies",
        "src/AssemblyInfo.cs",
    ],
)

# DLLs not provided by the Jellyfin host that must be bundled with the plugin.
genrule(
    name = "runtime_deps",
    srcs = [
        "@paket.tvguide_deps//google.protobuf:files",
        "@paket.tvguide_deps//openai:files",
        "@paket.tvguide_deps//system.clientmodel:files",
        "@paket.tvguide_deps//system.memory.data:files",
    ],
    outs = ["runtime_deps_out/Google.Protobuf.dll", "runtime_deps_out/OpenAI.dll", "runtime_deps_out/System.ClientModel.dll", "runtime_deps_out/System.Memory.Data.dll"],
    cmd = " && ".join([
        "cp $$(echo $(locations @paket.tvguide_deps//google.protobuf:files) | tr ' ' '\\n' | grep 'lib/net5.0/Google.Protobuf.dll') $(location runtime_deps_out/Google.Protobuf.dll)",
        "cp $$(echo $(locations @paket.tvguide_deps//openai:files) | tr ' ' '\\n' | grep 'lib/net6.0/OpenAI.dll') $(location runtime_deps_out/OpenAI.dll)",
        "cp $$(echo $(locations @paket.tvguide_deps//system.clientmodel:files) | tr ' ' '\\n' | grep 'lib/net10.0/System.ClientModel.dll') $(location runtime_deps_out/System.ClientModel.dll)",
        "cp $$(echo $(locations @paket.tvguide_deps//system.memory.data:files) | tr ' ' '\\n' | grep 'lib/net10.0/System.Memory.Data.dll') $(location runtime_deps_out/System.Memory.Data.dll)",
    ]),
)
