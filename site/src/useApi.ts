import { useEffect, useState } from 'react'

export type Loaded<T> =
  | { state: 'loading' }
  | { state: 'error'; error: Error & { notFound?: boolean } }
  | { state: 'ready'; data: T }

/**
 * Loads data for a page, and again every `refreshSeconds` if given.
 *
 * `key` names the data (say "profile:Benny"). Each answer is stored with the
 * key it was for, so when the page changes, the old page's data is never
 * shown as the new one's: until the new answer arrives, it's "loading".
 * Leaving a page also cancels any request still on its way.
 */
export function useApi<T>(load: (signal: AbortSignal) => Promise<T>, key: string, refreshSeconds?: number): Loaded<T> {
  const [stored, setStored] = useState<{ key: string; result: Loaded<T> } | null>(null)

  useEffect(() => {
    let controller = new AbortController()

    const run = () => {
      const { signal } = controller
      load(signal).then(
        (data) => setStored({ key, result: { state: 'ready', data } }),
        (error: Error) => {
          if (!signal.aborted) setStored({ key, result: { state: 'error', error } })
        },
      )
    }

    run()
    const timer = refreshSeconds
      ? setInterval(() => {
          controller.abort()
          controller = new AbortController()
          run() // The old data stays on screen until the new arrives.
        }, refreshSeconds * 1000)
      : undefined

    return () => {
      controller.abort()
      if (timer) clearInterval(timer)
    }
    // `load` is a new function on every render; `key` says when the data to load changed.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, refreshSeconds])

  return stored?.key === key ? stored.result : { state: 'loading' }
}
