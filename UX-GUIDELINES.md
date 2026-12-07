# Huishoudboek user interface guidelines

Use these guidelines when adding or changing a page, form, report, or navigation link. A user should be able to find the important number, understand its status, and see what to do next without reading the whole page.

## Make pages easy to scan

- Lead with the page’s purpose, key figures, and most useful action. Use short, specific headings and button labels. Prefer “Bankgegevens voor 6 rekeningen bijwerken” to “Maak uw overzicht weer actueel”.
- Group related tasks and links. Keep everyday controls easy to reach and put advanced options, calculation details, and history under clearly named sections. Make new pages easy to find from the relevant workflow and from **Meer**.
- Say shared things once, above the list or section they affect. Keep row-level messages for exceptions specific to that row. Use cards, tables, and charts where they make information easier to compare.

## Put explanations where users need them

- Put optional background and calculation details behind a nearby **ⓘ** button. Use a labeled button such as **Legenda** when it opens a key for a whole chart or calendar. Pop-ups must work with a click, tap, and keyboard, and be dismissible with Escape and a visible close button. Do not rely on hover alone.
- Keep information that changes how a figure should be read visible next to that figure. In **Beleggingen**, show “Gedeeltelijke waarde” or “Rendement onbekend”; the pop-up can explain which holdings are missing information. Keep urgent warnings and their next actions visible.
- On the dashboard, explain why meal vouchers are excluded from bank balances and forecasts beside the balances. In **Budgetten**, explain missing statement coverage once above the bars; keep each row focused on its category, usage, and remaining amount.

## Use icons and color with a clear meaning

- Pair icons with visible text for important actions and navigation. Compact status indicators can be icon-only when each has a distinct symbol, an accessible name, and a short explanation users can open. Keep the action to fix a problem visible separately.
- Use a pencil icon button to edit an item and a trash-can icon button to delete it. Give each button a localized accessible name, include the item name when relevant, and provide a visible focus indicator and a touch target of at least 44 by 44 pixels. Keep the final confirmation for deleting an item explicitly labeled.
- In **Te betalen facturen**, preserve the distinction between a manually linked bank transaction, an automatically confirmed payment without a saved link, no link, and a payment that needs review. In **Vaste posten**, distinguish expected payments, linked payments, missing bank data, payments to review, and payments not found.
- Don’t rely on color alone to convey financial risk or status. In the **Financiële kalender**, use the day-box background for past days, today, and future days, and separate symbols for financial risk. Keep disabled days muted and put the **Legenda** below the grid.

## Check the result

- Review the changed flow on desktop and mobile, in both themes and in Dutch and English. Check that labels wrap, actions remain easy to tap, and the page doesn’t scroll sideways.
- Try keyboard navigation and open and close any new pop-ups. Check the states that change what a user sees: empty, loading, incomplete data, an error or warning, and a normal populated view as applicable.
- Before finishing, ask: **Can I tell what matters here, what the data means, and what I can do next at a glance?**
