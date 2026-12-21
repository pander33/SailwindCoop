# Windows M2 fixture preflights

These development tools do not stage, install, or launch a game, server or
network listener. Output is diagnostic, not a launch manifest or permission to
run anything. There is deliberately no filesystem writer here.

- plan_ab.py verifies an approved source inventory and a prospective fresh A/B
  tree. Use --help for its explicit path and hash arguments.
- collect_existing_copy.py compares two explicitly named existing disposable
  copies with an independently SHA-pinned local receipt, and checks their
  original native product and prospective run/save locations. Keep the receipt
  out of Git in the private SailwindCoop.ExistingCopyQA.Receipts subdirectory
  of Windows TEMP. Use --help for the required options. The receipt is JSON
  with format (integer 1) and records A and B. Each record has root (absolute
  path), volume (UUID), serial (positive uint64), id (32 lowercase hex
  characters), product (old disposable product), and files (SHA-256 pins for
  exactly the native paths declared in BASE_FILES and OWNED_EDIT_FILES).
  The collector requires an already-vetted UnityPy 1.25.4. It does not install
  dependencies, read save contents or enumerate mods.
- existing_copy_contract.py and held_path_probe.py contain offline validation
  models, not trusted collectors, runtime gates, or native writer proofs.

Both Windows preflights require an independent .NET launcher TEMP observation
from the actual launcher context. They compare to Windows TEMP/TMP but cannot
attest how the submitted observation was obtained. Asset digest checks cannot
establish provenance or provide a live filesystem lease. Keep the fresh-only
runtime guard unchanged.

Synthetic tests (no game or Windows assets are opened):

    python -B -m unittest discover -s Tools/M2UnityQaStaging
