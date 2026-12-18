# Adjunct Content Delivery

- Status: proposed
- Deciders: TBC
- Date: 2026-12-15

Technical Story: [#1340](https://github.com/dlcs/protagonist/issues/1340)

## Context and Problem Statement

Adjuncts contain a `content` property that is used to serve binary content to an authenticated user.  It's described in the [docs](https://github.com/dlcs/public-docs/blob/2df4f7d513798b0d72232f2bee0b3b7cd686ee1f/src/src/content/docs/api-doc/adjuncts.mdx#L233) as

> The content property is only for adjuncts hosted by the platform and will give the same binary response as the publicId. The difference is that the publicId is subject to any authorization flow implied by the adjunct's roles, whereas the content URL is on the platform API and requires your API credentials rather than any external access control mechanism.

So `GET /customers/{c}/spaces/{s}/images/{i}/adjuncts/{a}/content` must:

- Be authenticated by API credentials
- Return the same bytes as the adjunct's `publicId`, which Orchestrator serves at `/adjuncts/{c}/{s}/{i}/{a}`.
- Not apply the access control derived from the roles

Typically, there's a split between API for serving admin actions and ingesting content, whereas orchestrator serves that content but doesn't know about the API credentials (only serving via roles). So the point of this document is to try and reconcile these points.

## Decision Drivers

- Consistency - if `publicId` changes in the future, this should also be reflected in the file bytes
- Protecting API - API is a single, small container used for quick operations - serving content can be onerous and also the responsibility of orchestrator
- Don't expose internal considerations - these include things like bucket names and regions coming from AWS
- API credentials are used to grant access and roles are not taken into consideration - the assumption is an admin user has the ability to view the content
- Limited credential exposure - any form of handing credentials to a client must be short-lived
- Existing cahced content should continue to be cached as-is, but the new endpoint should not be cached at all

## Considered Options

- API streams content from S3
- API redirects to a presigned S3 URL
- API proxies to Orchestrator, authorising with a server-to-server signed header
- API redirects to Orchestrator with a short-lived signed URL
- API redirects to Orchestrator, passing a token in a cookie
- API redirects to the adjunct's `publicId`, with a signature added

## Decision Outcome

Chosen option is: "API redirects to Orchestrator with a short-lived signed URL, for every adjunct".

Using orchestrator directly means we automatically pick up content modified by orchestrator (such as the top level id in an annotation) and avoids issues with API directly serving content so it only needs to perform a database lookup and a redirect.   Meanwhile, orchestrator can serve the content, and is authenticated by the API providing a token.  Finally, we'll make it so that every adjunct requires this token based auth to serve content, so that access is always provided by the API credentials.

We'll allow the amount of time a URL is valid to be set from an environment variable so it's configurable, but it should have a default value.

### Summary

- Consumer retrieves an adjunct with a `content` link (either hosted or uploaded) - the base URL points to API
- Consumer calls the `content` link which calls the API to check validity
  - If not valid, the consumer gets a `404` response
  - If it's valid (which it should be via an adjunct) then the API generates a token and responds with a `302` to the adjunct content location, with the query parameters and `Cache-Control: no-store`.
- Orchestrator receives the new request
  - If not valid (or ingestion hasn't finished etc.) respond with a `404`
  - If valid, orchestrator responds with the file byte
    - Every response on `/adjuncts-content/`, including errors, has `Cache-Control: private, no-store` so that nothing is cached

### Separate Route

A separate `/adjuncts-content/*` path is better, over allowing requests to be made to the existing `/adjuncts/*` path as this allows differing behaviour in a CDN so that we can avoid caching as a CDN can override `no-store`.

### Signature

Part of this will be providing a token that both orchestrator and API can understand.  The format of this will be HMAC-SHA256 over `adjc|v1|{expires}|{customer}/{space}/{asset}/{adjunctId}`, hex encoded. `expires` is a unix timestamp.   This includes details such as the `asset` and `adjunctId` so that the token is only valid for a single adjunct, and a new one *must* be generated for each individual adjunct.

This will also include a secret shared between orchestrator and API that is used by orchestrator to recompute the signature, similarly to how the orchestrator/cantaloupe token works.  This is how the token is kept from being entirely public, so the secret must be kept secure.  Additionally, the secret should contain at least 32 bytes and could be generated using `openssl rand -hex 32`.

Finally, the default lifetime will be set to 5 seconds, with a 1 second allowance for clock difference between orchestrator and API.  This is a bit "finger in the air", but it should comfortably cover the amount of time that a redirect takes to execute.   The "1 second time difference" is likely overkill as both are held within AWS, but this does guard against orchestrator running slightly ahead of the API. 

### Range Requests

Range requests will be accepted by orchestrator in the same way that adjuncts currently supports range requests.  However, there are some issues with it as trying to stream a 30 minute audio file when the validity of the token is seconds means that this won't work.  Although, PDFs also support range requests.  On the other hand, this issue is accepted as it wouldn't be possible to stream the video directly to a player anyway, as the player wouldn't be able to send API credentials.

As such, the documentation should be updated to note that while range requests are supported, the standard orchestrator flow is preferred for these requests and this new `content` endpoint should be used for file downloads only.

### Positive Consequences

- Content is identical to `publicId` as it's served by orchestrator
- The new path allows caching etc. to be disabled at a CDN level, without affecting existing content
- API has no need to serve content and doesn't require access to storage buckets.  Instead, it just requires a simple lookup that should be quick
- Access control is not required to access content, only API credentials
- Orchestrator is still in charge of serving all content, which can be scaled independently of API usage etc.

### Negative Consequences

- A new redirect in the API is required, rather than directly serving content which can add some latency
- The signed URL will be logged wherever query strings are logged - this is accepted as the token is only useful until it expires
- Range requests will stop working once the token expires
- Additional CDN rules are required to disable caching on the new path

## Pros and Cons of the Options

### API streams content from S3

#### Positive Consequences

- Single request, with no need for credentials to be passed publicly

#### Negative Consequences

- No rewritten annotation id's etc - it would only serve what is stored
- API would have to use `adjunct.Optimised` without serious rework, which differs from the orchestrator origin strategy retrieval, which can mean a `404` is served incorrectly
- API needs read access to the storage bucket
- Load is placed on the API due to serving content

### API redirects to a presigned S3 URL

#### Positive Consequences

- The API isn't required to serve content, it instead hands over to S3

#### Negative Consequences

- No rewritten annotation id's etc - it would only serve what is stored
- The presigned URL would contain the bucket name and region, which are details we want kept private

### API proxies to orchestrator, authorising with a server-to-server signed header

As the orchestrator → cantaloupe gateway token. API forwards the request to Orchestrator with a signed header.

#### Positive Consequences

- Content matches that coming from the `publicId` with rewritten annotation id's etc.
- No need for a redirect - clients directly receive the content

#### Negative Consequences

- The requests still pass through the API, meaning it's still serving content and receiving additional load, albeit less than if it was streamed from S3.

### API redirects to the adjunct's `publicId`, with a signature added

Orchestrator accepts the signature on its existing `/adjuncts/` route.

#### Positive Consequences

- No need for an additional route, so no changes to the CDN
- The redirect would be the same location as the `publicId`

#### Negative Consequences

- Signed responses share the same CDN behaviour as the current `/adjuncts/*` endpoint which can mean caching and other issues
- This new traffic couldn't be separately rate-limited from the existing traffic

### API redirects to Orchestrator, passing a token in a cookie

API sets a cookie on the redirect for Orchestrator to read.

#### Negative Consequences

- API and orchestrator can be on different hosts, so they don't share a domain
- This is a third-party cookie, which is best to avoid
- It's still a credential, so it just moves where it's set, rather than removing it entirely

## Additional Considerations

### Configuration

| Service      | AppSetting                            | Required? | Description                               | Default |
|--------------|---------------------------------------|-----------|-------------------------------------------|---------|
| API          | `AdjunctContentSigning:Secret`        | Y         | Shared secret, random and at least 32 bytes. `/content` returns 500 if not set | `null`  |
| API          | `AdjunctContentSigning:LifetimeSecs`  | N         | How long a signed URL is valid for        | `5`    |
| Orchestrator | `AdjunctContentSigning:Secret`        | Y         | Shared secret, as API. Signed requests are 403 if not set | `null`  |
| Orchestrator | `AdjunctContentSigning:ClockSkewSecs` | N         | Allowance for clock difference            | `1`     |


## Links

* PR [#1369](https://github.com/dlcs/protagonist/pull/1369)
* [RFC 024 - Adjunct Access Control](../rfcs/024-adjunct-access-control.md)
* [ADR 0011 - Orchestrator Proxy Rules](0011-orchestrator-proxy.md)
