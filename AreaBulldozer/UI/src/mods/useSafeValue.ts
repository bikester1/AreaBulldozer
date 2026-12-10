import { useEffect, useState } from "react";
import type { ValueBinding } from "cs2/api";

export function useSafeValue<T>(
    name: string,
    binding: ValueBinding<T> | undefined,
    fallback: T
): T {
    const [value, setValue] = useState<T>(() => {
        try {
            const current = binding?.value;
            return current === undefined ? fallback : current;
        } catch {
            return fallback;
        }
    });

    useEffect(() => {
        if (!binding || typeof binding.subscribe !== "function") {
            console.error(
                `[AreaBulldozer] Binding "${name}" is invalid and is skipped.`,
                binding
            );
            return;
        }

        let subscription: { readonly value: T; dispose(): void } | undefined;

        try {
            subscription = binding.subscribe((next) => setValue(next));

            const initial =
                subscription?.value !== undefined ? subscription.value : binding.value;

            if (initial !== undefined) {
                setValue(initial);
            }
        } catch (error) {
            console.error(
                `[AreaBulldozer] Binding "${name}": subscribe() failed.`,
                error
            );
            return;
        }

        return () => {
            try {
                subscription?.dispose();
            } catch (error) {
                console.error(
                    `[AreaBulldozer] Binding "${name}": dispose() failed.`,
                    error
                );
            }
        };
    }, [binding, name]);

    return value;
}
