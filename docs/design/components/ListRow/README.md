# ListRow

A row in a grouped list: a leading badge or avatar, a title, an optional subtitle, and a trailing chevron, chip or switch. Rows live inside a `Card`, separated by `hairline` dividers inset to the text.

**Anatomy**: min height 56px; badge `control-md` circle in a tone (`tone-*` fill, `tone-*-ink` icon) or an initials avatar; title `body`, subtitle `secondary`; trailing `chevron_right` in `ink-muted`.

**Rules**: the whole row is the tap target and opens its source (the email in Gmail, the conversation in Messages); avatars use the person's initials on a tone picked from their name, never a photo placeholder; overdue items add a `status` chip, not red text.
