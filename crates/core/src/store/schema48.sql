-- 0.7.10 stored a date of 0 for a Microsoft 365 message marked read or
-- flagged. Listing the folders that hold one again restores the dates.
UPDATE mailbox SET delta_link = NULL
 WHERE account_id IN (SELECT id FROM account WHERE kind = 'graph')
   AND id IN (SELECT mm.mailbox_id FROM message_mailbox mm JOIN message m ON m.id = mm.message_id WHERE m.date = 0);
