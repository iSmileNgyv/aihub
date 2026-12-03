# Tenancy decisions

- There is no API-key store. Add tenant-scoped revocation to member removal when keys are implemented.
- Pending invitations expire after seven days. Resend queues a notification event and retains the original expiry. An expired invitation can be replaced through member creation.
- Listing pending invitations requires `members.invite`. Existing custom roles retain their invitation and role-edit access through the legacy permission aliases.
- Permission sources cover tenant roles, direct and role-based grants on the requested resource, and platform overrides. API key scopes depend on API-key authentication.
