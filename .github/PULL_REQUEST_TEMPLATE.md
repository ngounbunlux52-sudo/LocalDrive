## Summary

<!-- Briefly describe what this Pull Request changes and why. -->

## Type of Change

- [ ] Bug fix (non-breaking change fixing an issue)
- [ ] New feature (non-breaking change adding functionality)
- [ ] Documentation / CI improvement
- [ ] Refactoring or performance improvement

## Verification Checklist

- [ ] `.\scripts\test.ps1` passes locally with zero failures
- [ ] `.\scripts\build.ps1 -Configuration Release -SelfContained $true` succeeds with zero errors
- [ ] No secrets, OAuth credentials, tokens, or personal data are included in code, tests, or screenshots
- [ ] Dirty VFS cache protection and process `ArgumentList` safety invariants are preserved
