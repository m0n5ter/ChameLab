# ChameLab API demo

Explore the Lua API without a connected device. **API overview and complete function catalog** lists the host functions exposed by the running app. Separate actions cover form inputs, logging, byte conversion, timers, package modules, plugin storage, native dialogs, library pickers, dictionaries, and preferences.

**Simulate nonce collection** compares fresh and repeated samples from fictional traces. **Compare replay verdicts** illustrates freshness checks with recorded outcomes. The dictionary and preference actions ask before saving to the library or changing a setting.

From the repository root, package the example with the ChameLab CLI:

```text
chamelab -c "plugin pack --folder software/chamelab/ChameLab.Plugins/Examples/api-demo --out api-demo.zip"
```

Open **Tools > Add tool > Import ZIP**, select `api-demo.zip`, and review the permissions before enabling it. If `chamelab.api-demo` is already installed, use **Tool details > Update tool**. Start with the overview action.

The companion [Device Demo](../device-demo/README.md) covers connected hardware and the multiple dictionary picker.

The icon is Lucide [code-xml](https://lucide.dev/icons/code-xml), downloaded from revision bc3f40176b3c9a1a1a926652a1c4de414d8d6356 and recolored. Its license is included in [ICON-LICENSE.txt](ICON-LICENSE.txt).
