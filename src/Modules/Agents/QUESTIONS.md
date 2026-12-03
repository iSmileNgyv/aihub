# Agents contract questions

- Is PATCH a full replacement or a partial update? The endpoint takes the same required fields as POST. The implementation saves a full snapshot and clears omitted optional fields.
- Do archived agents remain readable? Archived agents are excluded from GET and list. Existing version rows remain available for future consumers that already hold a version reference.
- Which default tenant roles can manage agents? Members can create, read and use them. Viewers can read. Admins and tenant owners can update and archive any agent. The creator's resource owner grant also authorizes updates, archiving and grant management. The resource user role grants read and use.
- Should a resource grant alone admit the collection route? Collection access requires tenant-level list permission, and resource read permissions determine which rows appear.
- What should happen when the engine omits `account_id`? The snapshot leaves it unset for the future runtime to resolve the tenant default. A supplied ID must be usable by the caller and match the provider.
