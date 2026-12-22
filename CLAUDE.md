@AGENTS.md

Once you think you're finished making a change, please commit it (not to `main`; create a branch if necessary to leave `main`).
Then get a review from OpenAI Codex with `bash scripts/codex-review.sh run` from your worktree (this can take many minutes), and address any of its findings that you think are appropriate.
The script runs `codex review` on the branch's commits since its merge base with `origin`'s `main` (with `-C <worktree>` and `-p nix-review`, which picks up my local ~/.codex/nix-review.config.toml granting access to the Nix daemon from Codex's sandbox), prints the verdict and findings, keeps the full transcript (a huge amount of text) in a local file whose path it prints, and records the round on `origin` at `refs/reviews/<branch>/<n>`.
CI's `codex-review` job fails a pull request whose change no recorded round reviewed, so don't call `codex review` directly: a round which is not recorded does not count.
Review the final head before pushing it, and review again after any change to it (a rebase which the change survives without conflict keeps its review; `bash scripts/codex-review.sh check` says whether the current head is covered).
Codex's content filter sometimes cuts a review off ("flagged for possible cybersecurity risk"): the script then records an interruption and exits 3. That is not a verdict, so run it once more. If the same change is cut off a second time, stop, and tell me.
Only if I then say that this particular pull request may go without the review, record that with `bash scripts/codex-review.sh waive --reason "..."`, whose one-line reason says that I agreed and why, and which CI shows as a warning. My agreement covers that pull request's change as it stands: not a later edit to it, nor another pull request. Never waive a review because it is slow, or because you disagree with its findings, and never write a record by hand. A waived change is not Codex-clean, so ask me before you queue it to merge.
Codex needs exclusive access to the working directory (it reads files, may run code, etc.): leave the checkout alone while the review runs, never run two reviews concurrently in the same worktree, and do not switch branches while one is running. A round after which the tree or HEAD differs from before is printed but not recorded; a change made and undone during the round is not detected, and its round is recorded even though Codex may have reviewed something else.

When you're reviewing code, please only say things like "None of these are blockers; ship it" if your findings really are pretty trivial.
We're trying for a high standard of correctness in this project, and latent bugs or error-prone phrasings *are* bad.

I think this project is super exciting! Real deterministic simulation and reproduction!
