# StyleProfile V3 production flow: issue #89

## Contract decision

`StyleProfile V3` keeps the public contract approved in issue #85. It stores owned
`ReferenceStyleAnalysis` and does not contain `EditingRecipe`; requiring
`EditingRecipe.Create` would force unavailable Windows OCR and exact palette values to
be invented.

## Mimic runtime

Install the pinned external runtime without modifying application dependencies:

```powershell
npm install --prefix tools/mimic-runtime mimic-reels-mcp@0.4.0 --save-exact
```

The package must retain npm integrity
`sha512-9qA6Z5Q9xsBkcvJ7lxTvTtSTMRgHJzurLoSdIhOpxEfg+wrHyzjfJ8O721yPxC7vq+17a3c7jUBZRTvA8J6Eag==`.
At runtime the adapter independently verifies the canonical installed package-tree
SHA-256 `e165433e710f1bf1b62ec5eb41201d900f3b81919d073245641212f10d6bdba8`
before recording Mimic commit
`25d1e8f7b8a2f98f960aca376d1ec2290a6e9db0` in provenance.

`Mimic:NodePath` may be an absolute path or the bare `node.exe`, which is resolved from
`PATH` to an absolute path. `Mimic:ServerEntryPath` may be absolute or relative to the
application workspace. `Mimic:WorkspacePath` must remain a relative contained path.

## Recovery

The owned Mimic result is atomically published as
`style-profiles/intake/{sessionId}/mimic-analysis.json`. Its deterministic artifact ID,
file SHA-256, size, parent reference artifact, analyzer version, commit, tool-schema
hash and reference SHA-256 are checked before reuse. A missing artifact permits one
Mimic call; a corrupt or conflicting artifact fails without a blind retry.
