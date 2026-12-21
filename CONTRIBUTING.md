# Contributing to Delta

Thanks for considering contributing to **Delta**! Bug reports, documentation improvements, connector enhancements, and code pull requests are all welcome.

## Getting Started

1. Fork the repository and create a branch from `main`.
2. Review [docs/operations/setup.md](docs/operations/setup.md) for prerequisites and component build instructions.
3. Verify the baseline test suite passes before making changes:

   ```powershell
   dotnet test Delta.slnx
   ```

## Pull Request Guidelines

- **Keep PRs focused.** Smaller, single-purpose pull requests are much easier to review and merge.
- **Add or update tests** for behavioral changes when practical, and confirm `dotnet test Delta.slnx` passes.
- **Never commit secrets or personal data.** Per-install settings live in `<data>\setup.json`, never in the repository.
- **Open an issue first for large changes** (new connectors, architecture changes, or database schema shifts) so we can align on design before you invest heavy effort.

## License & Contributor License Agreement (CLA)

Delta is open source under the **GNU Affero General Public License v3.0 ([AGPL-3.0](LICENSE))** so anyone can freely self-host, inspect, modify, and share it.

To accept pull requests, we ask first-time contributors to sign our short [Individual Contributor License Agreement (CLA)](CLA.md):

- **You keep copyright** to your own code (it is a license grant, not a copyright assignment).
- **Delta stays AGPL-3.0** for self-hosters and the open-source community.
- **Why we use a CLA:** It gives the project flexibility to offer commercial licenses, managed hosting, or App Store builds (such as iOS, where App Store terms conflict with AGPL) without having to track down every past contributor for relicensing approval.

### Signing the CLA

When you open your first pull request, an automated check will post a comment. Simply reply on the PR with:

```text
I have read the CLA Document and I hereby sign the CLA
```

Your signature is recorded once for your GitHub account and applies to future pull requests automatically.
