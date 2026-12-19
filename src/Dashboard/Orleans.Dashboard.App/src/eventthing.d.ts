declare module 'eventthing' {
  type Listener = (value: unknown, event: string) => void;
  const events: {
    on(event: string, listener: Listener): void;
    emit(event: string, value?: unknown): void;
    clearAll(): void;
  };
  export default events;
}
