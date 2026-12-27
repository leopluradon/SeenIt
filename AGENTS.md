# Notes for coding agents

## User-facing text: say it once, briefly, or not at all

The owner wants the interface to be terse. Every visible word should tell the person something
they need and can't already see. Explanations of why something works the way it does, reassurance,
and restatements of what a control already shows are clutter, and get removed.

The examples below come from The Gang, the owner's other app; the rule is the same here.

- **Cut justifications.** "Pairs seen together at least 30 times, so a short unlucky streak doesn't
  count" → "(30+ heists)". Nobody needs the reasoning on screen.
- **Don't repeat what's visible.** If a button says "Sit this one out", don't also print "You are
  playing." If the ✓/… next to each name shows who has agreed, don't add "everyone has to agree".
- **No taglines or instructions for the obvious.** No "Share either one; the link takes them
  straight here", no "Leave the code blank above to start one", no marketing lines on the home page.
- **Prefer a label over a sentence.** "Waiting on carol (away)", not "Waiting on carol, who is away."
  "None yet." / "No matches.", not "No campaign matching that search has pulled off a heist."
- **Detail goes in a tooltip**, where someone can look for it: hover text, a "full rule" toggle, a
  help panel. Hover text can be a full sentence; the page itself shouldn't be.
- **Keep what is actually information:** rules a player must know, errors, real state ("Table
  full", "Locked in for this round"), and numbers.

When adding or changing a screen, read its text back and delete anything that fails these tests.
When unsure, leave it out; the owner will ask for it back if it was needed.
