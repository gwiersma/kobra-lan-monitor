# Advanced tab

Settings and occasional-use features, each marked with how sure we are it works (*live-verified*, *wire-confirmed* or *guess*):

- **Settings:** login & security, and [Home Assistant (MQTT)](home-assistant.md).
- **Firmware:** the printer's current firmware version. The LAN protocol doesn't report available updates. The public version check needs a firmware manifest that isn't shipped yet, so it shows an error for now (tracked in #91). The *cloud OTA status* only shows what the printer's own cloud connection last reported, which stays empty in LAN mode.
- **Diagnostics:** live toolhead position and raw status.
- **Time-lapse videos:** browse the printer's time-lapses.
- **Unconfirmed commands:** disable steppers, and ACE **Feed** / **Unwind**. These are real command names from the printer's firmware that send without error, but no physical effect has been confirmed yet. They're kept as leads.
- **Confirmed not possible:** what the stock LAN protocol doesn't offer.

Dates next to some files are deliberately blank: for files tied to a print task the printer sometimes reports a meaningless counter instead of a timestamp.
