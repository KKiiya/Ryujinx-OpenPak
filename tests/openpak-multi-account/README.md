# OpenPak multi-account regression

Run with Python 3 and a .NET SDK (no package restore or network access needed):

```
python tests/openpak-multi-account/verify.py --dotnet /path/to/dotnet
```

The harness compiles the production `OpenPakWebAccount.cs` against an in-memory fake website API and a temporary account file. It checks that adding a second account keeps both accounts, known account ids are never merged by email, a stale local profile link is detached and repaired, a matching link is preserved, unlinked accounts survive a reload, rollback removes only the new account, and linking gives each account its own profile.
