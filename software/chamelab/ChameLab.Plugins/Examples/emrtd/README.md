# eMRTD reader

Connect a ChameleonUltra running firmware with the ISO 14443-4 session command (2901).
In ChameLab, open **Tools > Add tool > Import ZIP**, select [emrtd.zip](../emrtd.zip),
review the permissions and enable **eMRTD reader**. Select the access method and fill in the form:

- The second MRZ line, including the filler characters, from a two-line document.
- The document number, birth date and expiration date from the MRZ. Use YYMMDD for both dates.
- The six-digit card access number (CAN) for PACE.

Place the document on the HF antenna, press **Run** and hold it still. If reading fails,
correct the fields on the tool page and press **Run** again. The form retains your entries
while the tool is open, including when switching methods. The result dialog shows the
DG1 fields and the first DG2 portrait. The plugin returns only the access method, hash check
and whether a portrait was available. It does not store the access data or the document.

The reader supports ISO 14443-A, BAC and PACE ECDH-GM with standardized curves and 3DES or AES.
It selects supported PACE parameters from EF.CardAccess when available and otherwise uses BAC
with MRZ data. It checks the authentication exchange, secure messaging MACs and the hashes
of the data groups read against EF.SOD when available. It does not
verify the issuer's signature or certificate chain. DG2 supports ISO 19794-5 and 39794-5
with JPEG or JPEG 2000 images.

## CLI

For `plugin run --id chamelab.emrtd`, use `--action read` with `number`, `birth` and `expiry`,
`--action mrz` with `mrz`, or `--action can` with `can`. Supply these strings in the arguments JSON.

Use the same reader without installing the plugin. These examples use fictional data.

```text
hf emrtd info -n L898902C3 -d 740812 -e 120415 -i
hf emrtd info -m L898902C36UTO7408122F1204159ZE184226B<<<<<10 --bac
hf emrtd info --can 123456 --pace -i
hf emrtd dump -n L898902C3 -d 740812 -e 120415 --dir emrtd-dump
hf emrtd info --dir emrtd-dump -i
```

The flags follow [Proxmark3](https://github.com/RfidResearchGroup/proxmark3/blob/master/client/src/cmdhfemrtd.c).
Use `--doc`, `--date`, `--expiry`, `--mrz` and `--images` for the long forms. With no credentials,
the reader attempts open access. The `-i` option opens a viewer without saving the photo.
Only `dump` writes files. It exports EF.CardAccess, EF.COM, EF.SOD, DG1, DG2 and available
DG5-DG16 files listed by EF.COM, plus the extracted portrait. It skips fingerprint and iris
groups. The output directory defaults to the current folder. Use an empty directory to avoid
name collisions. Offline `info` reads `EF_DG1.bin` and, with `-i`, `EF_DG2.bin`.

## Source

The C# host implements the access and reading logic adapted from [passauf 0.6.1](https://github.com/aveao/passauf/tree/979178b4a231ee639d11dee0a851563e8c71fbae).
See [NOTICE.md](../../NOTICE.md). Rebuild the package from the repository root with

```text
chamelab -c "plugin pack --folder software/chamelab/ChameLab.Plugins/Examples/emrtd --out emrtd.zip"
```
