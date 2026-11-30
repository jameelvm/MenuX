-- Tenancy: W3C trace context on outbox rows (week 2 slice 5, NFR-OPS-03). The writer stores the producer
-- span's traceparent/tracestate; the relay copies them into SQS message attributes, so the consumer's span
-- continues the request's trace. Trace IDs are random and carry no personal data.

ALTER TABLE tenancy.outbox
    ADD COLUMN trace_parent text NULL,
    ADD COLUMN trace_state  text NULL;
