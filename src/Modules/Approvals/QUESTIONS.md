# Approvals decisions

- Approval permissions are `approvals.read` and `approvals.decide` because AUTHZ v1 does not specify approval permission names. Read defaults to tenant members, decision to owner/admin, and an explicit task-level approver grant can delegate both.
- The fake executor requests write approval. Money and destroy approvals require an OTP verifier before they can be decided. No verifier is available in the current identity integration.
- Pending requests expire when their task is cancelled. The cancellation and decision messages are asynchronous. The task saga applies a decision only for its current pending approval.
