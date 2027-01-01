# Notes for coding agents

Conventions for agents (and people) changing this repository.

## Mark migration code

Every piece of code that exists only to carry Mercury's own older state forward (old file names, keys or shapes, older
group-file fields, older board jobs or script versions, older plugin files, one-time data fixes) is tagged where it lives
with one greppable marker:

```
// MIGRATION: <what old state> -> <new state>; remove when <condition>
```

- Python: `# MIGRATION: …`
- Razor: `@* MIGRATION: … *@`
- JavaScript: `// MIGRATION: …`
- Docs: a `> MIGRATION:` line

Tag the tests and self-check steps that cover it too. Mercury is pre-release, so these paths are meant to be found and
removed together, and this must list every one:

```sh
grep -rn 'MIGRATION:' src plugins tests docs
```

Compatibility with other software (older Hermes versions or wire shapes, Vikunja variants, OS differences) is not a
migration and gets no marker. A change that adds migration code says so in its description, and reviews flag any that
isn't tagged.
