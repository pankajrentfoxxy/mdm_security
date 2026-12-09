import { Alert, Code, Text } from '@mantine/core';
import { ApiError } from './api/client';

/** Shows the problem code and correlation ID so support can trace any failure. */
export function ErrorBox({ error }: { error: unknown }) {
  if (error instanceof ApiError)
    return (
      <Alert color="red" title={error.code}>
        {error.message}
        {error.correlationId && <Text size="xs" mt="xs">Correlation ID: <Code>{error.correlationId}</Code></Text>}
      </Alert>
    );
  return <Alert color="red" title="error">{String(error)}</Alert>;
}
