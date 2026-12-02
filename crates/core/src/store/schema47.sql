-- Outlook can replace a message in Sent Items or Drafts under the same id.
-- Listing those folders again once lets sync fetch any version it missed.
UPDATE mailbox SET delta_link = NULL
 WHERE role IN ('sent', 'drafts') AND account_id IN (SELECT id FROM account WHERE kind = 'graph');
