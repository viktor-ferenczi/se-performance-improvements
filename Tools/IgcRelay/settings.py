"""Performance settings the runs use besides the option under test."""

# live: what a busy cluster runs. The faction tag cache serves the same relay walks, and the script options patch the
# same IGC methods for scripts on worker threads.
OPTIONS = {
    "default": {},
    "live": {
        "CacheFactionTagHashes": "true",
        "FixScriptCounter": "true",
        "FixScriptScheduler": "true",
        "FixScriptProxies": "true",
    },
}


def performance_cfg(name: str, fix: bool = True) -> str:
    options = OPTIONS[name] | {"FixIgcBroadcasts": str(fix).lower()}
    lines = "".join(f"<{key}>{value}</{key}>" for key, value in options.items())
    return f"<PerformanceConfig>{lines}</PerformanceConfig>"
