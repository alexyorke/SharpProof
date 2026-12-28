# Windows build lane for corpus repositories

Some corpus repositories target Windows only (WPF, WinForms, WinUI, or `-windows` target frameworks). The Linux build containers under `tests/oss-corpus/builds` cannot build them, so this lane builds them in a disposable Hyper-V guest instead.

## Requirements

- Windows host with Hyper-V enabled and Vagrant installed. Hyper-V needs an elevated shell.
- About 10 GiB for the box, and about 40 GB of disk for the linked clone.
- About 8 GB of RAM while the guest runs.

## Box

`gusztavvargadr/windows-11`, version `2601.0.0`, Hyper-V provider. The newer versions (`2607.x`) list a Hyper-V file that returns 404 on download, so this lane pins the version that downloads.

## Use

Run each command from an elevated shell in this directory.

```powershell
vagrant box add gusztavvargadr/windows-11 --provider hyperv --box-version 2601.0.0
vagrant up --provider hyperv
vagrant winrm -s powershell -c "C:\oss\build-repo.ps1 -Name TestStack.White -Url https://github.com/TestStack/White.git"
vagrant destroy -f
```

`build-repo.ps1` clones one repository at depth 1, installs the SDK named by its `global.json`, restores and builds one solution or project, and prints one JSON result object. The full log stays in the guest under `C:\oss\results`.

## Safety

The guest runs build scripts from third-party repositories, so treat it as untrusted:

- The Vagrantfile disables the `/vagrant` synced folder. The guest has no host folders.
- The guest uses the default NAT network.
- Run `vagrant destroy -f` after each pilot. Do not reuse a guest for repositories from different owners.

## Limits

- Results cover compile success only, and only for the target named on the command line.
- Audit extracts are not exported from this lane yet. Repositories that build here still need the extract step before `oss-audit` can include them.
- Windows evaluation licensing applies to the guest. The lane is for building open-source repositories, not for running Windows workloads.
