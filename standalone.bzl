"""The standalone repository owns its npm links. Atlas provides them at the root."""

load("@npm//:defs.bzl", "npm_link_all_packages")

def link_standalone_dependencies():
    if not native.package_name():
        npm_link_all_packages(name = "node_modules")
